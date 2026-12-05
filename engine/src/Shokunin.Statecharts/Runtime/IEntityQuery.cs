using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Runtime;

/// <summary>Which field a listing is ordered by. The tiebreak is ALWAYS Id, whichever is chosen.</summary>
public enum EntitySort
{
    CreatedUtc,
    Id
}

public enum SortOrder
{
    Asc,
    Desc
}

/// <summary>
/// One position in the total order a listing walks: the sort field's value plus the Id tiebreak.
/// Composite rather than single-field because entities created in the same tick are ordinary, and a
/// single-field cursor silently drops every tied row after the first when a tie spans a page boundary.
/// </summary>
public sealed record EntityKey(DateTime CreatedUtc, string Id);

/// <summary>
/// One page request. Filters are exact-match and compose with AND. After is the exclusive lower bound
/// in the requested order — null means the first page.
/// </summary>
public sealed record EntityQuery(
    string? EntityType,
    string? State,
    EntityStatus? Status,
    EntitySort Sort,
    SortOrder Order,
    EntityKey? After,
    int Limit,
    string? ParentId = null,
    bool RootOnly = false);

/// <summary>One page of results. Next is null when this is the final page.</summary>
public sealed record EntityPage(IReadOnlyList<EntityInstance> Items, EntityKey? Next);

/// <summary>
/// Listing and lightweight hierarchy rollup queries over the entity store. A SEPARATE port from
/// IEntityStore rather than more methods on it, and asynchronous where IEntityStore is synchronous.
/// </summary>
/// <remarks>
/// IEntityStore's synchrony is a decision, not an accident: it is called from inside workflow-core
/// step bodies during a synchronous, lock-held transition run (ADR-0022, ADR-0023), where blocking is
/// the point. This port serves HTTP listing and read-only hierarchy aggregation, where every provider's
/// query/index API is async-native.
/// </remarks>
public interface IEntityQuery
{
    Task<EntityPage> Query(EntityQuery q, CancellationToken ct);

    /// <summary>
    /// Computes an aggregated <see cref="ChildSummary"/> of all direct children whose
    /// <see cref="EntityInstance.ParentId"/> equals <paramref name="parentId"/> without loading
    /// child data payloads.
    /// </summary>
    Task<ChildSummary> SummarizeChildren(string parentId, CancellationToken ct);

    /// <summary>
    /// Returns the distinct <see cref="EntityInstance.ParentId"/> values referenced by existing
    /// child entities, used by startup reconciliation to recover parent notifications missed across
    /// a process restart.
    /// </summary>
    Task<IReadOnlyList<string>> ListParentIds(CancellationToken ct);
}
