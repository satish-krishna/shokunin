using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    private readonly StatechartCatalog _catalog;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ISyncWorkflowRunner _syncRunner;
    private readonly IEntityLock _entityLock;
    private readonly ILogger<StatechartDispatcher> _logger;
    private readonly IReadOnlyList<IEntityTransitionObserver> _observers;
    private readonly IWorkflowHost? _host;

    public StatechartDispatcher(
        IServiceScopeFactory scopeFactory,
        StatechartCatalog catalog,
        Func<DateTimeOffset> clock,
        ISyncWorkflowRunner syncRunner,
        IEntityLock entityLock,
        ILogger<StatechartDispatcher> logger,
        IEnumerable<IEntityTransitionObserver>? observers = null,
        IWorkflowHost? host = null)
    {
        _scopeFactory = scopeFactory;
        _catalog = catalog;
        _clock = clock;
        _syncRunner = syncRunner;
        _entityLock = entityLock;
        _logger = logger;
        _observers = observers is null ? [] : observers.ToArray();
        _host = host;
    }

    public async Task<string> Create(
        string id,
        string definitionId,
        int definitionVersion,
        JsonObject data,
        string? parentId = null)
    {
        if (parentId is not null)
        {
            if (string.IsNullOrWhiteSpace(parentId))
            {
                throw new ArgumentException("Parent entity id cannot be empty or whitespace.", nameof(parentId));
            }

            if (string.Equals(parentId, id, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Entity '{id}' cannot be its own parent.", nameof(parentId));
            }
        }

        var compiled = await _catalog.Get(definitionId, definitionVersion, CancellationToken.None)
            .ConfigureAwait(false);
        compiled.Validator.Validate(data);

        // Mirrors StatechartRuntime.Create's status computation exactly (Plan 1 parity).
        var def = compiled.Definition;
        var state = def.States[def.Initial];
        var status = state.Activity is not null ? EntityStatus.InProgress
                   : state.Terminal ? EntityStatus.Completed
                   : EntityStatus.WaitingOnHuman;

        // The pin (ADR-0031): written once, here, and never rewritten -- EntityInstance's
        // DefinitionId/DefinitionVersion/ParentId are init-only so a transition cannot drift it to
        // a later publish of the same definition id or silently reparent the entity.
        var entity = new EntityInstance
        {
            Id = id,
            EntityType = def.EntityType,
            DefinitionId = definitionId,
            DefinitionVersion = definitionVersion,
            ParentId = parentId,
            State = def.Initial,
            Status = status,
            Data = data,
            Seq = 0,
            CreatedUtc = _clock().UtcDateTime,
        };
        if (status == EntityStatus.Completed) entity.ClosedAt = _clock();

        // Scope-per-call: IEntityStore (EfEntityStore) is DI-Scoped -- never capture it as a field
        // on this singleton dispatcher, or ValidateScopes throws.
        using (var scope = _scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            if (parentId is not null && store.Load(parentId) is null)
            {
                throw new InvalidOperationException($"Parent entity '{parentId}' not found.");
            }

            store.Create(entity);   // the SINGLE creating write
        }

        if (!state.Terminal && state.Deadline is not null && _host is not null)
        {
            await EscalationArming.ArmPair(
                _host,
                id,
                def.Initial,
                armedSeq: 0,
                state.Deadline.After,
                state.Deadline.Emit,
                _logger).ConfigureAwait(false);
        }

        // Notify observers strictly off-stack after the entity has been persisted so hierarchy
        // coordinators can evaluate parent transitions without blocking Create or nesting locks.
        if (_observers.Count > 0)
        {
            foreach (var observer in _observers)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await observer.OnEntityCreated(id).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Entity transition observer {ObserverType} failed on create for entity {EntityId}.",
                            observer.GetType().Name, id);
                    }
                });
            }
        }

        // An initial state that declares an activity never reaches here: StatechartCatalog
        // rejects that shape at compile time (its own remarks carry the reasoning), so Create never
        // has to launch an initial activity -- which would need IActivityLauncher on this constructor,
        // and an activity-launcher double that routes completions back through Dispatch (this type's
        // own chaining mechanism) would turn that into a genuine constructor cycle.
        return id;
    }

    /// <remarks>
    /// The per-entity lock acquired below is NOT reentrant per key: an activity/timer completion
    /// (<see cref="IActivityLauncher.Launch"/> or an escalation callback) MUST dispatch off-stack
    /// (e.g. a detached <c>Task.Run</c>), never synchronously within a transition run, or it
    /// self-deadlocks against this same lock (see <c>OffStackDispatchInvariantTests</c>).
    /// </remarks>
    public async Task<DispatchOutcome> Dispatch(string entityId, StateEvent evt)
    {
        // One root span per inbound event (ADR: one-trace-per-dispatch). Started BEFORE the entity
        // load and BEFORE the lock, so both a missing entity and lock-acquisition contention live
        // inside the span; the outcome tag is set on every exit path -- most importantly
        // dropped_stale below, the epoch-gate drop that is otherwise silent.
        using var activity = StatechartDiagnostics.Source.StartActivity(StatechartDiagnostics.Spans.Dispatch);
        activity?.SetTag(StatechartDiagnostics.Tags.EntityId, entityId);
        activity?.SetTag(StatechartDiagnostics.Tags.EventType, evt.Type);
        if (evt.By is not null) activity?.SetTag(StatechartDiagnostics.Tags.EventBy, evt.By);
        if (evt.ArmedSeq is { } armed) activity?.SetTag(StatechartDiagnostics.Tags.ArmedSeq, armed);

        // The entity type is read off the ENTITY, not off an injected definition: this host may be
        // running many statecharts, and the entity already stores the value both the span tag and the
        // lock key need. Resolving the entity's compiled definition merely to learn it would be a
        // wasted catalog round trip.
        //
        // A STRING escapes the scope, never the entity. EntityInstance is materialized by a store whose
        // DbContext dies with the scope below, so an instance held past that point is one lazily-read
        // member away from being wrong. Only EntityType is wanted out here, so only EntityType leaves.
        string entityType;
        using (var typeScope = _scopeFactory.CreateScope())
        {
            var typeStore = typeScope.ServiceProvider.GetRequiredService<IEntityStore>();
            var loaded = typeStore.Load(entityId);
            if (loaded is null)
            {
                // The same message ApplyTransitionStep uses for the same condition. Stamped on the
                // span before it is thrown: an unknown entity id must not become the one dispatch
                // outcome that leaves no trace at all.
                var message = $"Entity '{entityId}' not found.";
                activity?.SetTag(StatechartDiagnostics.Tags.Outcome, StatechartDiagnostics.Outcomes.Error);
                activity?.SetStatus(ActivityStatusCode.Error, message);
                _logger.LogWarning(
                    "Event {EventType} dispatched to unknown entity {EntityId}.", evt.Type, entityId);
                throw new InvalidOperationException(message);
            }

            entityType = loaded.EntityType;
        }

        activity?.SetTag(StatechartDiagnostics.Tags.EntityType, entityType);

        // Correlation scope: every log inside this dispatch carries the same frozen keys the span
        // does, so traces and console logs stitch by one vocabulary (ADR).
        using var logScope = _logger.BeginScope(new Dictionary<string, object?>
        {
            [StatechartDiagnostics.Tags.EntityType] = entityType,
            [StatechartDiagnostics.Tags.EntityId] = entityId,
            [StatechartDiagnostics.Tags.EventType] = evt.Type,
        });

        DispatchOutcome outcome;
        var key = $"{entityType}:{entityId}";
        await using (var handle = await _entityLock.Acquire(
            key, wait: TimeSpan.FromSeconds(30), CancellationToken.None)
            .ConfigureAwait(false))
        {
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
                    return DispatchOutcome.DroppedStale; // dropped under the lock -- no transition
                }
            }

            var input = StateEventInput.Seed(
                entityId,
                evt.Type,
                evt.Payload,
                evt.By,
                fromActivity: evt.FromActivity,
                isArmed: evt.ArmedSeq.HasValue);

            // Run the transition SYNCHRONOUSLY to completion under the lock, persistSate:true so the
            // split-step instance is still persisted per pointer and ADR-0022 crash recovery is
            // preserved. The transition does not park (EnterStateStep launches the activity/timer via
            // StartWorkflow and returns), so it runs start-to-finish here; the child activity/timer/
            // bridge workflows go on the background host queue and run off this stack.
            WorkflowInstance instance;
            try
            {
                instance = await _syncRunner.RunWorkflowSync<object>(
                    TransitionWorkflow.Id, 1, input, reference: null,
                    timeOut: TimeSpan.FromSeconds(30), persistSate: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // RunWorkflowSync itself threw -- a real failure the caller must see, so mark the span and
                // rethrow. A step's OWN exception does NOT land here: the steps are ErrorBehavior=Terminate,
                // so a thrown step terminates the instance and this call RETURNS a Terminated instance
                // instead of throwing (handled just below).
                //
                // A sync-run TIMEOUT does not land here either, contrary to what this comment used to
                // claim. workflow-core 3.14.0's SyncWorkflowRunner turns the timeOut into a cancellation
                // token and simply exits its loop when the token trips, returning a still-Runnable
                // instance without throwing. That case is caught by the status check below instead.
                // The realistic arrivals here are a WorkflowNotRegisteredException, or the runner's own
                // bare InvalidOperationException when it cannot take workflow-core's host lock on the new
                // instance id.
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
                return DispatchOutcome.Error;
            }

            if (instance.Status != WorkflowStatus.Complete)
            {
                activity?.SetTag(StatechartDiagnostics.Tags.Outcome, StatechartDiagnostics.Outcomes.Error);
                activity?.SetStatus(ActivityStatusCode.Error, $"transition did not complete (status {instance.Status})");
                _logger.LogError(
                    "Transition for event {EventType} on entity {EntityId} returned status {Status} rather than "
                    + "Complete, so the run did not finish. The entity may have been advanced by an earlier step "
                    + "while a later one never ran, and the instance can still be resumed by the host outside the "
                    + "per-entity lock (issue #35).",
                    evt.Type, entityId, instance.Status);
                return DispatchOutcome.Error;
            }

            // The step's own verdict, read back off the instance data the sync runner returned -- the same
            // channel PostWriteSeq uses. A null here means ApplyTransitionStep never reached any of its
            // exits, which the checks above should already have caught; Error is the honest answer rather
            // than a cheerful default.
            outcome = StateEventInput.From((JsonObject)instance.Data).Outcome ?? DispatchOutcome.Error;
        }

        // Notify observers strictly AFTER the per-entity lock is released and off-stack so observers
        // (such as deferred command draining) can safely call back into Dispatch without deadlock or
        // deep stack recursion.
        if (_observers.Count > 0 && outcome is DispatchOutcome.Transitioned or DispatchOutcome.Failed)
        {
            foreach (var observer in _observers)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await observer.OnEntityChanged(entityId, outcome).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Entity transition observer {ObserverType} failed for entity {EntityId} after outcome {Outcome}.",
                            observer.GetType().Name, entityId, outcome);
                    }
                });
            }
        }

        return outcome;
    }
}
