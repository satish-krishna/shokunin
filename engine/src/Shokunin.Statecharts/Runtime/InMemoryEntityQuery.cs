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
            (q.Status is null || e.Status == q.Status));

        var ordered = Order(filtered, q).ToList();

        var afterIndex = q.After is null
            ? -1
            : ordered.FindIndex(e => e.CreatedUtc == q.After.CreatedUtc && e.Id == q.After.Id);

        var page = ordered.Skip(afterIndex + 1).Take(q.Limit + 1).ToList();

        // Limit + 1 is how "is there a next page" is answered without a second count query. The extra
        // row is fetched, used as the has-more signal, and discarded.
        var hasMore = page.Count > q.Limit;
        var items = hasMore ? page.Take(q.Limit).ToList() : page;
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return Task.FromResult(new EntityPage(items, next));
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
}
