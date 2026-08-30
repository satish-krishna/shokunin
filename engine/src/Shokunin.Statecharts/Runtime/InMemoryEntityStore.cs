using System.Collections.Generic;
using System.Linq;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// A single-threaded test double, by design: <see cref="Save"/>/<see cref="SaveWithLog"/> take no
/// lock, so a genuinely concurrent race across threads is undefined behavior here (the
/// dictionary/list are not thread-safe) rather than something this type fences the way
/// <c>EfEntityStore</c>/<c>MongoEntityStore</c> do against a real backend. Tests that need to prove
/// concurrent-write behavior (e.g. the seq fence, or Task 11's concurrent-<see cref="Create"/> race)
/// must run against a real store, not this one.
/// </summary>
public sealed class InMemoryEntityStore : IEntityStore
{
    private readonly Dictionary<string, EntityInstance> _entities = new();
    private readonly List<TransitionRecord> _log = new();

    public EntityInstance? Load(string id) =>
        _entities.TryGetValue(id, out var e) ? Clone(e) : null;

    /// <summary>A point-in-time snapshot of every stored entity, for InMemoryEntityQuery. Copied
    /// rather than exposed live so a caller enumerating a page cannot observe a concurrent write
    /// mid-enumeration. No lock is taken: this store is single-threaded by design (see the class
    /// remarks), the same as every other member here.</summary>
    internal IReadOnlyList<EntityInstance> Snapshot() =>
        _entities.Values.Select(Clone).ToList();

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

    /// <summary>Conditional and non-seq-advancing, mirroring the real stores' single UPDATE. See
    /// <see cref="IEntityStore.ClearPendingEnter"/> for why the non-advance is load-bearing.</summary>
    public void ClearPendingEnter(string id, long seq)
    {
        if (!_entities.TryGetValue(id, out var stored)) return;
        if (stored.PendingEnterSeq != seq) return;
        stored.PendingEnterSeq = null;
        stored.PendingEnterSince = null;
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

    // Ordered by Seq, matching EfEntityStore.Log and MongoEntityStore.Log -- a test double that
    // returned insertion order instead would let a Seq-ordering defect pass here and fail against a
    // real store.
    public IReadOnlyList<TransitionRecord> Log(string id) =>
        _log.Where(r => r.EntityId == id).OrderBy(r => r.Seq).ToList();

    // Clone so callers cannot mutate stored state without going through Save (models a real store).
    private static EntityInstance Clone(EntityInstance e) => new()
    {
        Id = e.Id, EntityType = e.EntityType,
        DefinitionId = e.DefinitionId, DefinitionVersion = e.DefinitionVersion,
        State = e.State, Status = e.Status,
        Data = (Newtonsoft.Json.Linq.JObject)e.Data.DeepClone(), Seq = e.Seq, ClosedAt = e.ClosedAt,
        CreatedUtc = e.CreatedUtc,
        PendingEnterSeq = e.PendingEnterSeq, PendingEnterSince = e.PendingEnterSince,
    };
}
