using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Diagnostics;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Runtime;

public sealed class StatechartRuntime
{
    private readonly StatechartDefinition _def;
    private readonly IEntityStore _store;
    private readonly TransitionResolver _resolver;
    private readonly DataSchemaValidator _validator;
    private readonly IActivityInvoker _activities;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<StatechartRuntime> _logger;

    // logger defaults to NullLogger so the 6 direct (non-DI) hand-constructions in the test suite --
    // and any embedding host that predates telemetry -- keep compiling and running unchanged; a host
    // that wants console/log visibility passes a real ILogger<StatechartRuntime>.
    public StatechartRuntime(StatechartDefinition def, IEntityStore store, IPathBinder binder,
        IActivityInvoker activities, Func<DateTimeOffset> clock, ILogger<StatechartRuntime>? logger = null)
    {
        _def = def;
        _store = store;
        _resolver = new TransitionResolver(binder);
        _validator = new DataSchemaValidator(def.DataSchema);
        _activities = activities;
        _clock = clock;
        _logger = logger ?? NullLogger<StatechartRuntime>.Instance;
    }

    public EntityInstance Create(string id, JObject initialData)
    {
        _validator.Validate(initialData);
        var state = _def.States[_def.Initial];
        var status = state.Terminal ? EntityStatus.Completed
                   : state.Activity is null ? EntityStatus.WaitingOnHuman
                   : EntityStatus.InProgress;

        // DefinitionId/DefinitionVersion have no catalog to read from at this call site, and this is
        // PERMANENT, not transient: this in-memory runtime has no catalog access at all, is exercised
        // only by the engine test suite (never wired into the service), and Task 4's dispatcher
        // rewiring (ADR-0031, slice 2) does not touch this type. EntityInstance.UnpinnedDefinitionId
        // is a deliberate, unmistakable sentinel -- NOT a plausible-looking stand-in like reusing
        // EntityType, which a real catalog id could one day equal and so silently look correct. 1 is
        // a placeholder version -- deliberately NOT _def.Version, which is the statechart document's
        // own internal version field and is never the catalog-assigned DefinitionVersion (see
        // EntityInstance.DefinitionVersion's own remarks).
        var entity = new EntityInstance
        {
            Id = id, EntityType = _def.EntityType,
            DefinitionId = EntityInstance.UnpinnedDefinitionId(_def.EntityType), DefinitionVersion = 1,
            State = _def.Initial,
            Status = status, Data = initialData, Seq = 0,
            CreatedUtc = _clock().UtcDateTime
        };
        if (state.Terminal) entity.ClosedAt = _clock();
        _store.Create(entity);                                  // the SINGLE write for creation

        // launch the initial activity AFTER the write (no second entity write); its emitted events
        // chain via the queue, same as a normal transition. A terminal initial state never launches
        // an activity, matching the transition case below.
        var queue = new Queue<StateEvent>();
        if (!state.Terminal && state.Activity is not null)
            foreach (var emitted in _activities.Invoke(state.Activity, entity))
                queue.Enqueue(emitted);
        Drain(id, queue);
        return _store.Load(id)!;
    }

    public void Dispatch(string entityId, StateEvent evt)
    {
        var queue = new Queue<StateEvent>();
        queue.Enqueue(evt);
        Drain(entityId, queue);
    }

    // Dispatch/Drain process events via a work QUEUE rather than recursive re-entry: a target
    // state's activity (invoked after the single write below) can emit events that chain arbitrarily
    // -- a long automated sequence, or a self-loop like build.failed -> build re-entering the same
    // state -- and recursion would grow the call stack with the chain length instead of iterating it.
    private void Drain(string entityId, Queue<StateEvent> queue)
    {
        while (queue.Count > 0)
        {
            var evt = queue.Dequeue();

            // One span per dequeued event, mirroring the durable dispatcher's one-span-per-dispatch
            // model so both runtimes emit one observability vocabulary (ADR). Correlation scope carries
            // the same frozen keys to every log inside this iteration.
            using var activity = StatechartDiagnostics.Source.StartActivity(StatechartDiagnostics.Spans.Dispatch);
            activity?.SetTag(StatechartDiagnostics.Tags.EntityType, _def.EntityType);
            activity?.SetTag(StatechartDiagnostics.Tags.EntityId, entityId);
            activity?.SetTag(StatechartDiagnostics.Tags.EventType, evt.Type);
            if (evt.By is not null) activity?.SetTag(StatechartDiagnostics.Tags.EventBy, evt.By);
            using var logScope = _logger.BeginScope(new Dictionary<string, object?>
            {
                [StatechartDiagnostics.Tags.EntityType] = _def.EntityType,
                [StatechartDiagnostics.Tags.EntityId] = entityId,
                [StatechartDiagnostics.Tags.EventType] = evt.Type,
            });

            var entity = _store.Load(entityId) ?? throw new InvalidOperationException($"Entity '{entityId}' not found.");
            var state = _def.States[entity.State];

            var merged = (JObject)entity.Data.DeepClone();
            if (evt.Payload is not null) merged.Merge(evt.Payload, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });

            // Both calls take `merged` RAW (unwrapped) -- Resolve wraps it internally as
            // {"data": merged} for guard evaluation (ADR-0017); do not wrap it here too.
            var transition = _resolver.Resolve(state, evt.Type, merged);
            if (transition is null)
            {
                // Unhandled event: drop (standard statechart behavior) -- but no longer silently.
                StatechartDiagnostics.StampUnhandled(activity, entity.State);
                _logger.LogInformation(
                    "Event {EventType} is unhandled in state {State} for entity {EntityId}; dropped (no transition).",
                    evt.Type, entity.State, entityId);
                continue;
            }

            _validator.Validate(merged);         // reject a malformed write before it persists

            var from = entity.State;
            var target = _def.States[transition.To];
            var status = target.Terminal ? EntityStatus.Completed
                       : target.Activity is null ? EntityStatus.WaitingOnHuman
                       : EntityStatus.InProgress;

            // The ATTEMPT now; the transitioned VERDICT only after SaveWithLog commits (issue #1).
            StatechartDiagnostics.StampTransitionAttempt(activity, from, transition.To, status.ToString(), transition.When);

            entity.Data = merged;
            entity.State = transition.To;
            entity.Status = status;
            if (target.Terminal) entity.ClosedAt = _clock();
            // ONE atomic commit: the seq-fenced write and its transition-log append together (Task 8
            // of the statechart-durability plan closed the two-separate-commit defect here too).
            var record = new TransitionRecord(
                PseudoKey.New(), entityId, entity.Seq, from, evt.Type, transition.When, transition.To, evt.By,
                _clock());
            _store.SaveWithLog(entity, record);

            StatechartDiagnostics.StampCommitted(activity, record.Seq);
            _logger.LogInformation(
                "Transition {From} --{EventType}--> {To} committed for entity {EntityId} (status {Status}).",
                from, evt.Type, transition.To, entityId, status);

            // launch the activity AFTER the write (no entity write); its emitted events chain via the
            // queue. A terminal target never launches an activity.
            if (!target.Terminal && target.Activity is not null)
                foreach (var emitted in _activities.Invoke(target.Activity, entity))
                    queue.Enqueue(emitted);
        }
    }
}
