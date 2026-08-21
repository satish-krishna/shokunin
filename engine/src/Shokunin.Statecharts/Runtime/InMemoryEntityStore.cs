using System.Collections.Generic;
using System.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed class InMemoryEntityStore : IEntityStore
{
    private readonly Dictionary<string, EntityInstance> _entities = new();
    private readonly List<TransitionRecord> _log = new();

    public EntityInstance? Load(string id) =>
        _entities.TryGetValue(id, out var e) ? Clone(e) : null;

    public void Create(EntityInstance entity)
    {
        if (_entities.ContainsKey(entity.Id))
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        _entities[entity.Id] = Clone(entity);
    }

    public void Save(EntityInstance entity)
    {
        if (!_entities.TryGetValue(entity.Id, out var stored))
            throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
        if (stored.Seq != entity.Seq)
            throw new ConcurrencyException($"Stale write to '{entity.Id}': expected seq {stored.Seq}, got {entity.Seq}.");
        var toStore = Clone(entity);   // Clone already deep-copies Data (models a real store)
        toStore.Seq = entity.Seq + 1;
        _entities[entity.Id] = toStore;
    }

    public void AppendLog(TransitionRecord record) => _log.Add(record);

    public void SaveWithLog(EntityInstance entity, TransitionRecord record)
    {
        if (!_entities.TryGetValue(entity.Id, out var stored))
            throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
        if (stored.Seq != entity.Seq)
            throw new ConcurrencyException($"Stale write to '{entity.Id}': expected seq {stored.Seq}, got {entity.Seq}.");
        // Both mutations happen here, in one synchronous, single-threaded dictionary/list op --
        // trivially atomic (no interleaving is possible between them).
        var toStore = Clone(entity);
        toStore.Seq = entity.Seq + 1;
        _entities[entity.Id] = toStore;
        _log.Add(record);
    }

    public IReadOnlyList<TransitionRecord> Log(string id) =>
        _log.Where(r => r.EntityId == id).ToList();

    // Clone so callers cannot mutate stored state without going through Save (models a real store).
    private static EntityInstance Clone(EntityInstance e) => new()
    {
        Id = e.Id, EntityType = e.EntityType, State = e.State, Status = e.Status,
        Data = (Newtonsoft.Json.Linq.JObject)e.Data.DeepClone(), Seq = e.Seq, ClosedAt = e.ClosedAt
    };
}
