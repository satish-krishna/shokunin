using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;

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
    private readonly IWorkflowHost _host;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartDefinition _def;
    private readonly DataSchemaValidator _validator;
    private readonly Func<DateTimeOffset> _clock;

    public StatechartDispatcher(
        IWorkflowHost host, IServiceScopeFactory scopeFactory, StatechartDefinition def, Func<DateTimeOffset> clock)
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

        _host = host;
        _scopeFactory = scopeFactory;
        _def = def;
        _validator = new DataSchemaValidator(def.DataSchema);
        _clock = clock;
    }

    public Task<string> Create(string id, JObject data)
    {
        _validator.Validate(data);

        // Mirrors StatechartRuntime.Create's status computation exactly (Plan 1 parity).
        var state = _def.States[_def.Initial];
        var status = state.Terminal ? EntityStatus.Completed
                   : state.Activity is null ? EntityStatus.WaitingOnHuman
                   : EntityStatus.InProgress;

        var entity = new EntityInstance
        {
            Id = id,
            EntityType = _def.EntityType,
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

    public async Task Dispatch(string entityId, StateEvent evt)
    {
        if (evt.ArmedSeq is { } armedSeq)
        {
            // The epoch gate -- single home. Scope-per-call load; drop silently (no transition
            // workflow started, no state change, no log entry) on a seq mismatch. A normal event
            // (ArmedSeq null) skips this block entirely and is never gated.
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var current = store.Load(entityId);
            if (current is null || current.Seq != armedSeq) return;
        }

        await _host.StartWorkflow(TransitionWorkflow.Id, new StateEventInput
        {
            EntityId = entityId,
            Type = evt.Type,
            Payload = evt.Payload,
            By = evt.By,
        }).ConfigureAwait(false);
    }
}
