using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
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

    public StatechartRuntime(StatechartDefinition def, IEntityStore store, IPathBinder binder,
        IActivityInvoker activities, Func<DateTimeOffset> clock)
    {
        _def = def;
        _store = store;
        _resolver = new TransitionResolver(binder);
        _validator = new DataSchemaValidator(def.DataSchema);
        _activities = activities;
        _clock = clock;
    }

    public EntityInstance Create(string id, JObject initialData)
    {
        _validator.Validate(initialData);
        var entity = new EntityInstance
        {
            Id = id, EntityType = _def.EntityType, State = _def.Initial,
            Status = EntityStatus.InProgress, Data = initialData, Seq = 0
        };
        _store.Create(entity);
        var queue = new Queue<StateEvent>();
        EnterState(entity, queue);      // enter the initial state
        Drain(id, queue);
        return _store.Load(id)!;
    }

    public void Dispatch(string entityId, StateEvent evt)
    {
        var queue = new Queue<StateEvent>();
        queue.Enqueue(evt);
        Drain(entityId, queue);
    }

    // Dispatch/Drain process events via a work QUEUE rather than recursive re-entry: an activity's
    // emitted events (EnterState below) can chain arbitrarily -- a long automated sequence, or a
    // self-loop like build.failed -> build re-entering the same state -- and recursion would grow
    // the call stack with the chain length instead of iterating it.
    private void Drain(string entityId, Queue<StateEvent> queue)
    {
        while (queue.Count > 0)
        {
            var evt = queue.Dequeue();
            var entity = _store.Load(entityId) ?? throw new InvalidOperationException($"Entity '{entityId}' not found.");
            var state = _def.States[entity.State];

            var merged = (JObject)entity.Data.DeepClone();
            if (evt.Payload is not null) merged.Merge(evt.Payload, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });

            // Both calls take `merged` RAW (unwrapped) -- Resolve wraps it internally as
            // {"data": merged} for guard evaluation (ADR-0017); do not wrap it here too.
            var transition = _resolver.Resolve(state, evt.Type, merged);
            if (transition is null) continue;   // unhandled event: drop (standard statechart behavior)

            _validator.Validate(merged);         // reject a malformed write before it persists

            var from = entity.State;
            entity.Data = merged;
            entity.State = transition.To;
            entity.Status = EntityStatus.InProgress;
            _store.Save(entity);
            _store.AppendLog(new TransitionRecord(entityId, entity.Seq, from, evt.Type, transition.When, transition.To, evt.By, _clock()));

            EnterState(entity, queue);
        }
    }

    private void EnterState(EntityInstance entity, Queue<StateEvent> queue)
    {
        var state = _def.States[entity.State];
        if (state.Terminal)
        {
            entity.Status = EntityStatus.Completed;
            entity.ClosedAt = _clock();
            _store.Save(entity);
            return;
        }
        if (state.Activity is null)
        {
            entity.Status = EntityStatus.WaitingOnHuman;
            _store.Save(entity);
            return;
        }
        entity.Status = EntityStatus.InProgress;
        _store.Save(entity);
        foreach (var emitted in _activities.Invoke(state.Activity, entity))
            queue.Enqueue(emitted);
    }
}
