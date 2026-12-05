using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Listing over the engine's entity query port, with parsing, JMESPath data filtering, field
/// projection, and bounds modeled as Errors. Sits beside EntityReader for the same reason
/// EntityReader exists: the endpoint stays a translation layer and the decisions live where they
/// can be tested without HTTP.
/// </summary>
public sealed class EntityLister(IEntityQuery entities)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    private static readonly JmesPathBinder JmesPath = new();

    public Result<EntityQuery> BuildQuery(
        string? type,
        string? state,
        string? status,
        string? sort,
        string? order,
        EntityKey? after,
        int? limit,
        string? parentId = null,
        bool? rootOnly = null)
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

        var normalizedParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId;
        var parsedRootOnly = rootOnly ?? false;
        if (normalizedParentId is not null && parsedRootOnly)
            return Error.Validation("parentId and rootOnly=true cannot be combined.");

        return new EntityQuery(
            string.IsNullOrWhiteSpace(type) ? null : type,
            string.IsNullOrWhiteSpace(state) ? null : state,
            parsedStatus,
            parsedSort,
            parsedOrder,
            after,
            parsedLimit,
            normalizedParentId,
            parsedRootOnly);
    }

    /// <summary>Validates an optional JMESPath filter expression evaluated against each entity's <c>data</c>.</summary>
    public Result<string?> ParseFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return Result<string?>.Success(null);
        }

        var trimmed = filter.Trim();
        try
        {
            _ = JmesPath.Select(new JsonObject(), trimmed);
        }
        catch (Exception ex)
        {
            return Error.Validation($"invalid filter '{trimmed}': {ex.Message}");
        }

        return Result<string?>.Success(trimmed);
    }

    /// <summary>Validates an optional comma-separated list of JMESPath field projections against entity <c>data</c>.</summary>
    public Result<IReadOnlyList<string>?> ParseFields(string? fields)
    {
        if (string.IsNullOrWhiteSpace(fields))
        {
            return Result<IReadOnlyList<string>?>.Success(null);
        }

        var parts = fields.Split(',');
        var parsed = new List<string>(parts.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in parts)
        {
            var expr = raw.Trim();
            if (string.IsNullOrEmpty(expr))
            {
                return Error.Validation("fields must be a comma-separated list of non-empty JMESPath expressions.");
            }

            try
            {
                _ = JmesPath.Select(new JsonObject(), expr);
            }
            catch (Exception ex)
            {
                return Error.Validation($"invalid field expression '{expr}': {ex.Message}");
            }

            if (seen.Add(expr))
            {
                parsed.Add(expr);
            }
        }

        return Result<IReadOnlyList<string>?>.Success(parsed);
    }

    public Task<EntityPage> List(EntityQuery q, CancellationToken ct) =>
        List(q, dataFilter: null, ct);

    /// <summary>
    /// Executes <paramref name="q"/>, optionally filtering entities by a JMESPath predicate over
    /// <see cref="EntityInstance.Data"/> while preserving strict keyset pagination across all
    /// persistence providers.
    /// </summary>
    public async Task<EntityPage> List(EntityQuery q, string? dataFilter, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dataFilter))
        {
            return await entities.Query(q, ct);
        }

        var matched = new List<EntityInstance>(q.Limit + 1);
        var batchSize = Math.Min(Math.Max(q.Limit * 2, DefaultLimit), MaxLimit);
        var cursor = q.After;

        while (matched.Count <= q.Limit)
        {
            var batch = await entities.Query(q with { After = cursor, Limit = batchSize }, ct);
            foreach (var item in batch.Items)
            {
                if (MatchesFilter(item.Data, dataFilter))
                {
                    matched.Add(item);
                    if (matched.Count > q.Limit)
                    {
                        break;
                    }
                }
            }

            if (matched.Count > q.Limit || batch.Next is null || batch.Items.Count == 0)
            {
                break;
            }

            cursor = batch.Next;
        }

        var hasMore = matched.Count > q.Limit;
        var items = hasMore ? matched.Take(q.Limit).ToList() : matched;
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return new EntityPage(items, next);
    }

    /// <summary>Projects only the requested JMESPath expressions out of <paramref name="data"/>.</summary>
    public static Dictionary<string, object?> ProjectData(JsonObject data, IReadOnlyList<string> fields)
    {
        var projected = new Dictionary<string, object?>(fields.Count, StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var selection = JmesPath.Select(data, field);
            projected[field] = selection.Found && selection.Value is not null
                ? JsonSerializer.SerializeToElement(selection.Value)
                : null;
        }

        return projected;
    }

    private static bool MatchesFilter(JsonObject data, string filter)
    {
        var selection = JmesPath.Select(data, filter);
        if (!selection.Found || selection.Value is null)
        {
            return false;
        }

        return selection.Value switch
        {
            JsonValue val => val.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => false,
                JsonValueKind.String => !string.IsNullOrEmpty(val.GetValue<string>()),
                _ => true,
            },
            JsonArray arr => arr.Count > 0,
            JsonObject obj => obj.Count > 0,
            _ => false,
        };
    }
}
