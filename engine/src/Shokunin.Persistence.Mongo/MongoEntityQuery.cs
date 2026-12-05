using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// IEntityQuery over the entities collection. Filters, keyset, sort and limit all run server-side.
/// </summary>
/// <remarks>
/// MongoDB compares strings by binary byte order by default, which is exactly what COLLATE "C" gives
/// on Postgres (see EfEntityQuery's remarks) and what StringComparer.Ordinal gives in memory. No
/// collation is configured on this collection, this index, or these queries -- and that omission is
/// deliberate, not an oversight. Setting a collation here would make Mongo the outlier and break the
/// three-way ordering agreement this slice depends on. This property is proven, not merely asserted:
/// EntityQueryContractTests.Id_ordering_is_byte_order_not_locale_order seeds "a"/"B"/"b" specifically
/// because those three strings sort differently under byte order than under a locale collation -- an
/// earlier version of that fact used ids that sorted identically either way and passed regardless of
/// which ordering was actually in effect, proving nothing. Do not "simplify" this by adding a
/// collation, and do not "tidy" that fact's ids without re-reading its comment.
/// </remarks>
public sealed class MongoEntityQuery(IMongoDatabase database) : IEntityQuery
{
    private readonly IMongoCollection<EntityDocument> _collection =
        database.GetCollection<EntityDocument>("entities");

    public async Task<EntityPage> Query(EntityQuery q, CancellationToken ct)
    {
        var b = Builders<EntityDocument>.Filter;
        var filter = b.Empty;

        if (q.EntityType is not null) filter &= b.Eq(d => d.EntityType, q.EntityType);
        if (q.State is not null) filter &= b.Eq(d => d.State, q.State);
        if (q.Status is not null) filter &= b.Eq(d => d.Status, q.Status.Value);
        if (q.ParentId is not null) filter &= b.Eq(d => d.ParentId, q.ParentId);
        if (q.RootOnly) filter &= b.Eq(d => d.ParentId, null);

        if (q.After is not null) filter &= Keyset(b, q);

        var sort = Sort(q);

        // Limit + 1 answers "is there a next page" without a second count query -- a count is a
        // second full pass over the matched set, and this slice exists partly to remove exactly that.
        var documents = await _collection
            .Find(filter)
            .Sort(sort)
            .Limit(q.Limit + 1)
            .ToListAsync(ct);

        var hasMore = documents.Count > q.Limit;
        var items = (hasMore ? documents.Take(q.Limit) : documents).Select(ToInstance).ToList();
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return new EntityPage(items, next);
    }

    public async Task<ChildSummary> SummarizeChildren(string parentId, CancellationToken ct)
    {
        var buckets = await _collection.Aggregate()
            .Match(d => d.ParentId == parentId)
            .Group(
                d => new { d.EntityType, d.State, d.Status },
                g => new ChildSummaryBucket(g.Key.EntityType, g.Key.State, g.Key.Status, g.Count()))
            .ToListAsync(ct);

        return ChildSummary.FromBuckets(buckets);
    }

    public async Task<IReadOnlyList<string>> ListParentIds(CancellationToken ct)
    {
        var filter = Builders<EntityDocument>.Filter.Ne(d => d.ParentId, null);
        using var cursor = await _collection.DistinctAsync(d => d.ParentId!, filter, cancellationToken: ct);
        return await cursor.ToListAsync(ct);
    }

    private static FilterDefinition<EntityDocument> Keyset(
        FilterDefinitionBuilder<EntityDocument> b, EntityQuery q)
    {
        var c = q.After!.CreatedUtc;
        var i = q.After.Id;

        // After is a VALUE comparison against the cursor's own (CreatedUtc, Id) pair, never a
        // positional Skip and never a lookup of the named row -- the row the cursor names may no
        // longer exist (A_cursor_naming_an_absent_row_still_advances), and Skip would silently
        // re-walk or drop rows under concurrent writes between pages. Written in expanded form
        // (a < b OR (a == b AND c > d)) to match EfEntityQuery's shape so the two adapters read side
        // by side. The Id tiebreak is ascending in BOTH CreatedUtc directions -- that looks like an
        // inconsistency but is deliberate: ties are always broken ascending, matching the
        // (createdAt desc, entityId asc) index and the EF adapter's ThenBy(Id).
        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => b.Or(
                b.Lt(d => d.CreatedUtc, c),
                b.And(b.Eq(d => d.CreatedUtc, c), b.Gt(d => d.EntityId, i))),
            (EntitySort.CreatedUtc, SortOrder.Asc) => b.Or(
                b.Gt(d => d.CreatedUtc, c),
                b.And(b.Eq(d => d.CreatedUtc, c), b.Gt(d => d.EntityId, i))),
            (EntitySort.Id, SortOrder.Desc) => b.Lt(d => d.EntityId, i),
            _ => b.Gt(d => d.EntityId, i),
        };
    }

    private static SortDefinition<EntityDocument> Sort(EntityQuery q)
    {
        var s = Builders<EntityDocument>.Sort;
        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) =>
                s.Descending(d => d.CreatedUtc).Ascending(d => d.EntityId),
            (EntitySort.CreatedUtc, SortOrder.Asc) =>
                s.Ascending(d => d.CreatedUtc).Ascending(d => d.EntityId),
            (EntitySort.Id, SortOrder.Desc) => s.Descending(d => d.EntityId),
            _ => s.Ascending(d => d.EntityId),
        };
    }

    private static EntityInstance ToInstance(EntityDocument d) => new()
    {
        Id = d.EntityId,
        ParentId = d.ParentId,
        EntityType = d.EntityType,
        DefinitionId = d.DefinitionId,
        DefinitionVersion = d.DefinitionVersion,
        State = d.State,
        Status = d.Status,
        Data = d.Data,
        Seq = d.Seq,
        ClosedAt = d.ClosedAt,
        CreatedUtc = d.CreatedUtc
    };
}
