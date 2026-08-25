using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Diagnostics;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The minimal dispatcher (ADR-0015, Plan 2 Task 6): one <see cref="TransitionWorkflow"/> instance
/// per inbound event, a fresh DI scope per call (never a captured <see cref="IEntityStore"/> --
/// <c>EfEntityStore</c> is registered Scoped), and the epoch gate's single home. This is the seam
/// Plan 4's HTTP intake sits behind and the target of every activity launcher's/escalation timer's
/// completion callback -- the chaining mechanism that walks the full lifecycle: an activity's
/// COMPLETION is the next event, routed back through <see cref="Dispatch"/>.
/// </summary>
public sealed class StatechartDispatcher : IStatechartDispatcher
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartDefinition _def;
    private readonly DataSchemaValidator _validator;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ISyncWorkflowRunner _syncRunner;
    private readonly IEntityLock _entityLock;
    private readonly ILogger<StatechartDispatcher> _logger;

    public StatechartDispatcher(
        IServiceScopeFactory scopeFactory,
        StatechartDefinition def,
        Func<DateTimeOffset> clock,
        ISyncWorkflowRunner syncRunner,
        IEntityLock entityLock,
        ILogger<StatechartDispatcher> logger)
    {
        // Fail fast at host boot: the durable path cannot launch an initial state's activity (Create
        // writes the entity InProgress and returns without launching it -- see Create's own note), so
        // such an entity would sit InProgress forever with no running work. Reject it loudly here
        // rather than silently stall at runtime. NOT a load-time check: Plan 1's in-memory
        // StatechartRuntime.Create DOES launch an initial activity, so this shape is valid there --
        // rejecting it in the shared StatechartLoader would break a real in-memory capability.
        var initial = def.States[def.Initial];
        if (!initial.Terminal && initial.Activity is not null)
            throw new NotSupportedException(
                $"The durable dispatcher cannot launch an initial state's activity: initial state " +
                $"'{def.Initial}' declares activity '{initial.Activity}'. Model the kickoff as a " +
                "transition out of an activity-less initial state until the durable path grows a real " +
                "initial-activity launch (Plan 1's in-memory runtime does launch it).");

        _scopeFactory = scopeFactory;
        _def = def;
        _validator = new DataSchemaValidator(def.DataSchema);
        _clock = clock;
        _syncRunner = syncRunner;
        _entityLock = entityLock;
        _logger = logger;
    }

    public Task<string> Create(string id, JObject data)
    {
        _validator.Validate(data);

        // Mirrors StatechartRuntime.Create's status computation exactly (Plan 1 parity).
        var state = _def.States[_def.Initial];
        var status = state.Terminal ? EntityStatus.Completed
                   : state.Activity is null ? EntityStatus.WaitingOnHuman
                   : EntityStatus.InProgress;

        // DefinitionId/DefinitionVersion have no catalog to read from at this call site yet -- this is
        // TRANSIENT: Task 4 (ADR-0031, slice 2) replaces this whole construction with the
        // caller-supplied pin once IStatechartDispatcher.Create's signature changes to accept the real
        // catalog id/version. Until then, EntityInstance.UnpinnedDefinitionId is a deliberate,
        // unmistakable sentinel -- NOT a plausible-looking stand-in like reusing EntityType, which a
        // real catalog id could one day equal and so silently look correct. 1 is a placeholder version
        // -- deliberately NOT _def.Version, which is the statechart document's own internal version
        // field and is never the catalog-assigned DefinitionVersion (see
        // EntityInstance.DefinitionVersion's own remarks).
        var entity = new EntityInstance
        {
            Id = id,
            EntityType = _def.EntityType,
            DefinitionId = EntityInstance.UnpinnedDefinitionId(_def.EntityType),
            DefinitionVersion = 1,
            State = _def.Initial,
            Status = status,
            Data = data,
            Seq = 0,
        };
        if (state.Terminal) entity.ClosedAt = _clock();

        // Scope-per-call: IEntityStore (EfEntityStore) is DI-Scoped -- never capture it as a field
        // on this singleton dispatcher, or ValidateScopes throws.
        using (var scope = _scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(entity);   // the SINGLE creating write
        }

        // A non-terminal initial state that declares an activity is out of scope here: no fixture
        // in this plan's suite has one (feature.statechart.json's "plan" state has no activity), and
        // launching it from the dispatcher would need IActivityLauncher on this constructor, which
        // an activity-launcher test double that routes completions back through Dispatch (this
        // task's own chaining mechanism) would turn into a genuine constructor cycle. A general
        // fix routes an initial activity launch through the same EnterStateStep the transition
        // workflow already uses (a synthetic first transition) rather than duplicating the launch
        // logic here -- left for when a fixture actually needs it.
        return Task.FromResult(id);
    }

    /// <remarks>
    /// The per-entity lock acquired below is NOT reentrant per key: an activity/timer completion
    /// (<see cref="IActivityLauncher.Launch"/> or an escalation callback) MUST dispatch off-stack
    /// (e.g. a detached <c>Task.Run</c>), never synchronously within a transition run, or it
    /// self-deadlocks against this same lock (see <c>OffStackDispatchInvariantTests</c>).
    /// </remarks>
    public async Task Dispatch(string entityId, StateEvent evt)
    {
        // One root span per inbound event (ADR: one-trace-per-dispatch). Started BEFORE the lock so
        // acquisition contention lives inside the span; the outcome tag is set on every exit path --
        // most importantly dropped_stale below, the epoch-gate drop that is otherwise silent.
        using var activity = StatechartDiagnostics.Source.StartActivity(StatechartDiagnostics.Spans.Dispatch);
        activity?.SetTag(StatechartDiagnostics.Tags.EntityType, _def.EntityType);
        activity?.SetTag(StatechartDiagnostics.Tags.EntityId, entityId);
        activity?.SetTag(StatechartDiagnostics.Tags.EventType, evt.Type);
        if (evt.By is not null) activity?.SetTag(StatechartDiagnostics.Tags.EventBy, evt.By);
        if (evt.ArmedSeq is { } armed) activity?.SetTag(StatechartDiagnostics.Tags.ArmedSeq, armed);

        // Correlation scope: every log inside this dispatch carries the same frozen keys the span
        // does, so traces and console logs stitch by one vocabulary (ADR).
        using var logScope = _logger.BeginScope(new Dictionary<string, object?>
        {
            [StatechartDiagnostics.Tags.EntityType] = _def.EntityType,
            [StatechartDiagnostics.Tags.EntityId] = entityId,
            [StatechartDiagnostics.Tags.EventType] = evt.Type,
        });

        var key = $"{_def.EntityType}:{entityId}";
        await using var handle = await _entityLock.Acquire(
            key, wait: TimeSpan.FromSeconds(30), CancellationToken.None)
            .ConfigureAwait(false);

        // The epoch gate now lives INSIDE the lock (closes the ADR-0022 (c) TOCTOU: no concurrent
        // event can advance seq between this check and the transition's own write, because that
        // event would be blocked on this same lock). Same load-and-compare as before, just fenced
        // by the lock. A normal event (ArmedSeq null) skips this block entirely and is never gated.
        if (evt.ArmedSeq is { } armedSeq)
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var current = store.Load(entityId);
            if (current is null || current.Seq != armedSeq)
            {
                // The epoch-gate drop -- otherwise a completely silent early return. Mark the span
                // AND log a warning so a stale escalation timeout that never escalated is visible in
                // a trace backend and at the console, not invisible in both.
                activity?.SetTag(StatechartDiagnostics.Tags.Outcome, StatechartDiagnostics.Outcomes.DroppedStale);
                _logger.LogWarning(
                    "Epoch-gate dropped stale event {EventType} for entity {EntityId}: armedSeq={ArmedSeq}, currentSeq={CurrentSeq}.",
                    evt.Type, entityId, armedSeq, current?.Seq);
                return; // dropped under the lock -- no transition
            }
        }

        var input = new StateEventInput
        {
            EntityId = entityId,
            Type = evt.Type,
            Payload = evt.Payload,
            By = evt.By,
        };

        // Run the transition SYNCHRONOUSLY to completion under the lock, persistSate:true so the
        // split-step instance is still persisted per pointer and ADR-0022 crash recovery is
        // preserved. The transition does not park (EnterStateStep launches the activity/timer via
        // StartWorkflow and returns), so it runs start-to-finish here; the child activity/timer/
        // bridge workflows go on the background host queue and run off this stack.
        WorkflowInstance instance;
        try
        {
            instance = await _syncRunner.RunWorkflowSync(
                TransitionWorkflow.Id, 1, input, reference: null,
                timeOut: TimeSpan.FromSeconds(30), persistSate: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // RunWorkflowSync itself threw (e.g. a sync-run timeout) -- a real failure the caller must
            // see, so mark the span and rethrow. A step's OWN exception does NOT land here: the steps
            // are ErrorBehavior=Terminate, so a thrown step terminates the instance and this call
            // RETURNS a Terminated instance instead of throwing (handled just below).
            activity?.SetTag(StatechartDiagnostics.Tags.Outcome, StatechartDiagnostics.Outcomes.Error);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Transition run for event {EventType} on entity {EntityId} threw.", evt.Type, entityId);
            throw;
        }

        // A terminated instance means a step failed (ErrorBehavior=Terminate) -- the entity was NOT
        // advanced by this event. Without this the span would dispose with no outcome at all, making a
        // blown-up dispatch indistinguishable from a normal one in the trace (the fourth silent seam).
        // Not rethrown: a race-loser terminating cleanly and being re-dispatched by a caller is the
        // established contract (ADR-0022, ConcurrentEventsSerializeTests) -- this only makes it visible.
        if (instance.Status == WorkflowStatus.Terminated)
        {
            activity?.SetTag(StatechartDiagnostics.Tags.Outcome, StatechartDiagnostics.Outcomes.Error);
            activity?.SetStatus(ActivityStatusCode.Error, "transition terminated (a step failed)");
            _logger.LogWarning(
                "Transition for event {EventType} on entity {EntityId} terminated; the entity was not advanced by this event.",
                evt.Type, entityId);
        }
    }
}
