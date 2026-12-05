using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// IEntityQuery over InMemoryEntityStore. String ordering is ORDINAL, which is what COLLATE "C" on
/// Postgres and Mongo's binary string ordering both reduce to — so all three adapters agree on "in
/// order" by construction rather than by luck. Using the culture-sensitive default comparer here
/// would make this adapter the odd one out and break the keyset walk's provider parity.
/// </summary>
public sealed class InMemoryEntityQuery(InMemoryEntityStore store) : IEntityQuery
{
    public Task<EntityPage> Query(EntityQuery q, CancellationToken ct)
    {
        var filtered = store.Snapshot().Where(e =>
            (q.EntityType is null || e.EntityType == q.EntityType) &&
            (q.State is null || e.State == q.State) &&
            (q.Status is null || e.Status == q.Status) &&
            (q.ParentId is null || e.ParentId == q.ParentId) &&
            (!q.RootOnly || e.ParentId is null));

        var ordered = Order(filtered, q).ToList();

        var page = After(ordered, q).Take(q.Limit + 1).ToList();

        // Limit + 1 is how "is there a next page" is answered without a second count query. The extra
        // row is fetched, used as the has-more signal, and discarded.
        var hasMore = page.Count > q.Limit;
        var items = hasMore ? page.Take(q.Limit).ToList() : page;
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return Task.FromResult(new EntityPage(items, next));
    }

    public Task<ChildSummary> SummarizeChildren(string parentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var buckets = store.Snapshot()
            .Where(e => e.ParentId == parentId)
            .GroupBy(e => (e.EntityType, e.State, e.Status))
            .Select(g => new ChildSummaryBucket(g.Key.EntityType, g.Key.State, g.Key.Status, g.Count()));

        return Task.FromResult(ChildSummary.FromBuckets(buckets));
    }

    public Task<IReadOnlyList<string>> ListParentIds(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<string> parents = store.Snapshot()
            .Where(e => e.ParentId is not null)
            .Select(e => e.ParentId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return Task.FromResult(parents);
    }

    private static IEnumerable<EntityInstance> Order(IEnumerable<EntityInstance> source, EntityQuery q) =>
        (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => source
                .OrderByDescending(e => e.CreatedUtc)
                .ThenBy(e => e.Id, StringComparer.Ordinal),
            (EntitySort.CreatedUtc, SortOrder.Asc) => source
                .OrderBy(e => e.CreatedUtc)
                .ThenBy(e => e.Id, StringComparer.Ordinal),
            (EntitySort.Id, SortOrder.Desc) => source
                .OrderByDescending(e => e.Id, StringComparer.Ordinal),
            _ => source.OrderBy(e => e.Id, StringComparer.Ordinal),
        };

    private static IEnumerable<EntityInstance> After(IEnumerable<EntityInstance> source, EntityQuery q)
    {
        if (q.After is null) return source;

        var c = q.After.CreatedUtc;
        var i = q.After.Id;

        // A VALUE predicate, not a positional search: `After` is the exclusive lower bound in the
        // requested order, so a cursor naming a row that is no longer present must still filter
        // correctly rather than resolving to "not found" and restarting from the first page. This is
        // the same shape the EF and Mongo adapters express as a WHERE clause, so all three adapters
        // agree on what a cursor means. The Id tiebreak is ascending in BOTH CreatedUtc directions,
        // matching Order above.
        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => source.Where(
                e => e.CreatedUtc < c
                     || (e.CreatedUtc == c && StringComparer.Ordinal.Compare(e.Id, i) > 0)),
            (EntitySort.CreatedUtc, SortOrder.Asc) => source.Where(
                e => e.CreatedUtc > c
                     || (e.CreatedUtc == c && StringComparer.Ordinal.Compare(e.Id, i) > 0)),
            (EntitySort.Id, SortOrder.Desc) => source.Where(
                e => StringComparer.Ordinal.Compare(e.Id, i) < 0),
            _ => source.Where(e => StringComparer.Ordinal.Compare(e.Id, i) > 0),
        };
    }
}
