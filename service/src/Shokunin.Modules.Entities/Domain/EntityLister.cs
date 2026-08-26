using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Listing over the engine's entity query port, with parsing and bounds modeled as Errors. Sits
/// beside EntityReader for the same reason EntityReader exists: the endpoint stays a translation
/// layer and the decisions live where they can be tested without HTTP.
/// </summary>
public sealed class EntityLister(IEntityQuery entities)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public Result<EntityQuery> BuildQuery(
        string? type, string? state, string? status, string? sort, string? order, EntityKey? after, int? limit)
    {
        EntityStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            // Enum.TryParse accepts numeric strings, so "99" parses to an undefined EntityStatus that
            // then falls through every switch arm in the adapters and silently drops the filter.
            // IsDefined is what rejects it.
            if (!Enum.TryParse<EntityStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
                return Error.Validation($"unknown status '{status}'.");
            parsedStatus = s;
        }

        var parsedSort = EntitySort.CreatedUtc;
        if (!string.IsNullOrWhiteSpace(sort))
        {
            if (!Enum.TryParse(sort, ignoreCase: true, out parsedSort) || !Enum.IsDefined(parsedSort))
                return Error.Validation($"unknown sort '{sort}'; expected 'createdUtc' or 'id'.");
        }

        // The default direction depends on the field: newest-first is what a caller means by
        // "createdUtc", and a-to-z is what they mean by "id".
        var parsedOrder = parsedSort == EntitySort.CreatedUtc ? SortOrder.Desc : SortOrder.Asc;
        if (!string.IsNullOrWhiteSpace(order))
        {
            if (!Enum.TryParse(order, ignoreCase: true, out parsedOrder) || !Enum.IsDefined(parsedOrder))
                return Error.Validation($"unknown order '{order}'; expected 'asc' or 'desc'.");
        }

        var parsedLimit = limit ?? DefaultLimit;
        if (parsedLimit < 1 || parsedLimit > MaxLimit)
            return Error.Validation($"limit must be between 1 and {MaxLimit}.");

        return new EntityQuery(
            string.IsNullOrWhiteSpace(type) ? null : type,
            string.IsNullOrWhiteSpace(state) ? null : state,
            parsedStatus,
            parsedSort,
            parsedOrder,
            after,
            parsedLimit);
    }

    public Task<EntityPage> List(EntityQuery q, CancellationToken ct) => entities.Query(q, ct);
}
