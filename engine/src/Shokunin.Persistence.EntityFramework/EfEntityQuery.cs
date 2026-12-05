using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// IEntityQuery over StatechartDbContext. Every filter, the keyset predicate, the ordering and the
/// limit are pushed into SQL — nothing is folded in application memory, which is the whole point of
/// the port existing separately from IEntityStore.
/// </summary>
/// <remarks>
/// The keyset predicate is written in expanded form (a &lt; b OR (a = b AND c &gt; d)) rather than as a
/// row-value comparison ((a, c) &lt; (b, d)), because EF Core 8 cannot translate row-value
/// comparison. The expanded form produces the same plan against the (CreatedUtc, Id) index.
/// Ordering by Id relies on the column's COLLATE "C" declaration in StatechartDbContext, which is
/// what makes this adapter agree with the Mongo and in-memory adapters about "in order".
/// </remarks>
public sealed class EfEntityQuery(StatechartDbContext db) : IEntityQuery
{
    public async Task<EntityPage> Query(EntityQuery q, CancellationToken ct)
    {
        var rows = db.Entities.AsNoTracking().AsQueryable();

        if (q.EntityType is not null) rows = rows.Where(r => r.EntityType == q.EntityType);
        if (q.State is not null) rows = rows.Where(r => r.State == q.State);
        if (q.Status is not null) rows = rows.Where(r => r.Status == q.Status);
        if (q.ParentId is not null) rows = rows.Where(r => r.ParentId == q.ParentId);
        if (q.RootOnly) rows = rows.Where(r => r.ParentId == null);

        rows = ApplyKeyset(rows, q);
        rows = ApplyOrder(rows, q);

        // Limit + 1 answers "is there a next page" without a second count query. The extra row is
        // fetched, used as the has-more signal, and discarded.
        var page = await rows.Take(q.Limit + 1).ToListAsync(ct);

        var hasMore = page.Count > q.Limit;
        var items = (hasMore ? page.Take(q.Limit) : page).Select(ToInstance).ToList();
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return new EntityPage(items, next);
    }

    public async Task<ChildSummary> SummarizeChildren(string parentId, CancellationToken ct)
    {
        var buckets = await db.Entities.AsNoTracking()
            .Where(r => r.ParentId == parentId)
            .GroupBy(r => new { r.EntityType, r.State, r.Status })
            .Select(g => new ChildSummaryBucket(g.Key.EntityType, g.Key.State, g.Key.Status, g.Count()))
            .ToListAsync(ct);

        return ChildSummary.FromBuckets(buckets);
    }

    public async Task<IReadOnlyList<string>> ListParentIds(CancellationToken ct) =>
        await db.Entities.AsNoTracking()
            .Where(r => r.ParentId != null)
            .Select(r => r.ParentId!)
            .Distinct()
            .ToListAsync(ct);

    private static IQueryable<EntityRow> ApplyKeyset(IQueryable<EntityRow> rows, EntityQuery q)
    {
        if (q.After is null) return rows;

        var c = q.After.CreatedUtc;
        var i = q.After.Id;

        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => rows.Where(
                r => r.CreatedUtc < c || (r.CreatedUtc == c && string.Compare(r.Id, i) > 0)),
            (EntitySort.CreatedUtc, SortOrder.Asc) => rows.Where(
                r => r.CreatedUtc > c || (r.CreatedUtc == c && string.Compare(r.Id, i) > 0)),
            (EntitySort.Id, SortOrder.Desc) => rows.Where(r => string.Compare(r.Id, i) < 0),
            _ => rows.Where(r => string.Compare(r.Id, i) > 0),
        };
    }

    private static IQueryable<EntityRow> ApplyOrder(IQueryable<EntityRow> rows, EntityQuery q) =>
        (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => rows.OrderByDescending(r => r.CreatedUtc).ThenBy(r => r.Id),
            (EntitySort.CreatedUtc, SortOrder.Asc) => rows.OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id),
            (EntitySort.Id, SortOrder.Desc) => rows.OrderByDescending(r => r.Id),
            _ => rows.OrderBy(r => r.Id),
        };

    private static EntityInstance ToInstance(EntityRow r) => new()
    {
        Id = r.Id,
        ParentId = r.ParentId,
        EntityType = r.EntityType,
        DefinitionId = r.DefinitionId,
        DefinitionVersion = r.DefinitionVersion,
        State = r.State,
        Status = r.Status,
        Data = r.Data,
        Seq = r.Seq,
        ClosedAt = r.ClosedAt,
        CreatedUtc = DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc)
    };
}
