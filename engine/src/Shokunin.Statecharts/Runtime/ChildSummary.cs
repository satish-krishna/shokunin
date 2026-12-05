using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// One aggregated count bucket returned by a provider's child-rollup query, grouped by direct
/// child <see cref="EntityType"/>, <see cref="State"/>, and <see cref="Status"/>.
/// </summary>
public sealed record ChildSummaryBucket(string EntityType, string State, EntityStatus Status, int Count);

/// <summary>
/// Aggregated counts for one child <c>EntityType</c> under a parent entity.
/// </summary>
public sealed record ChildTypeSummary(
    int Total,
    int Active,
    IReadOnlyDictionary<string, int> ByState,
    IReadOnlyDictionary<string, int> ByStatus);

/// <summary>
/// Live, read-only rollup of an entity's direct children, exposed to statechart guards under the
/// top-level <c>children</c> JMESPath root alongside <c>data</c>.
/// </summary>
/// <remarks>
/// All <see cref="EntityStatus"/> keys are always populated with integer counts (defaulting to
/// <c>0</c>) in <see cref="ByStatus"/> and in each <see cref="ChildTypeSummary.ByStatus"/> so
/// JMESPath guards like <c>children.byStatus.failed &gt; `0`</c> and
/// <c>children.byStatus.inProgress == `0`</c> always evaluate to booleans rather than <c>null</c>.
/// <see cref="Active"/> equals <c>inProgress + waitingOnHuman</c>.
/// </remarks>
public sealed record ChildSummary(
    int Total,
    int Active,
    IReadOnlyDictionary<string, int> ByState,
    IReadOnlyDictionary<string, int> ByStatus,
    IReadOnlyDictionary<string, ChildTypeSummary> ByType)
{
    private static readonly string[] AllStatusKeys = BuildAllStatusKeys();

    public static ChildSummary Empty { get; } = new(
        Total: 0,
        Active: 0,
        ByState: new Dictionary<string, int>(StringComparer.Ordinal),
        ByStatus: CreateZeroStatusCounts(),
        ByType: new Dictionary<string, ChildTypeSummary>(StringComparer.Ordinal));

    /// <summary>
    /// Builds a normalized <see cref="ChildSummary"/> from provider-computed
    /// <see cref="ChildSummaryBucket"/> rows so every persistence provider yields identical rollup
    /// structure and key casing.
    /// </summary>
    public static ChildSummary FromBuckets(IEnumerable<ChildSummaryBucket> buckets)
    {
        ArgumentNullException.ThrowIfNull(buckets);

        var total = 0;
        var active = 0;
        var byState = new Dictionary<string, int>(StringComparer.Ordinal);
        var byStatus = CreateZeroStatusCounts();
        var perType = new Dictionary<string, TypeAccumulator>(StringComparer.Ordinal);

        foreach (var bucket in buckets)
        {
            if (bucket.Count <= 0)
            {
                continue;
            }

            var statusKey = FormatStatusKey(bucket.Status);
            var isActive = IsActiveStatus(bucket.Status);

            total += bucket.Count;
            if (isActive)
            {
                active += bucket.Count;
            }

            byState[bucket.State] = byState.GetValueOrDefault(bucket.State) + bucket.Count;
            byStatus[statusKey] = byStatus.GetValueOrDefault(statusKey) + bucket.Count;

            if (!perType.TryGetValue(bucket.EntityType, out var acc))
            {
                acc = new TypeAccumulator();
                perType[bucket.EntityType] = acc;
            }

            acc.Total += bucket.Count;
            if (isActive)
            {
                acc.Active += bucket.Count;
            }

            acc.ByState[bucket.State] = acc.ByState.GetValueOrDefault(bucket.State) + bucket.Count;
            acc.ByStatus[statusKey] = acc.ByStatus.GetValueOrDefault(statusKey) + bucket.Count;
        }

        if (total == 0)
        {
            return Empty;
        }

        var byType = new Dictionary<string, ChildTypeSummary>(perType.Count, StringComparer.Ordinal);
        foreach (var (type, acc) in perType)
        {
            byType[type] = new ChildTypeSummary(acc.Total, acc.Active, acc.ByState, acc.ByStatus);
        }

        return new ChildSummary(total, active, byState, byStatus, byType);
    }

    /// <summary>
    /// Materializes this summary as a <c>camelCase</c> <see cref="JsonObject"/> suitable for
    /// JMESPath guard evaluation under the <c>children</c> root.
    /// </summary>
    public JsonObject ToJsonObject()
    {
        var byTypeNode = new JsonObject();
        foreach (var (type, typeSummary) in ByType)
        {
            byTypeNode[type] = new JsonObject
            {
                ["total"] = typeSummary.Total,
                ["active"] = typeSummary.Active,
                ["byState"] = ToIntMap(typeSummary.ByState),
                ["byStatus"] = ToIntMap(typeSummary.ByStatus),
            };
        }

        return new JsonObject
        {
            ["total"] = Total,
            ["active"] = Active,
            ["byState"] = ToIntMap(ByState),
            ["byStatus"] = ToIntMap(ByStatus),
            ["byType"] = byTypeNode,
        };
    }

    public static string FormatStatusKey(EntityStatus status) =>
        JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

    public static bool IsActiveStatus(EntityStatus status) =>
        status is EntityStatus.InProgress or EntityStatus.WaitingOnHuman;

    private static Dictionary<string, int> CreateZeroStatusCounts()
    {
        var map = new Dictionary<string, int>(AllStatusKeys.Length, StringComparer.Ordinal);
        foreach (var key in AllStatusKeys)
        {
            map[key] = 0;
        }

        return map;
    }

    private static string[] BuildAllStatusKeys()
    {
        var values = Enum.GetValues<EntityStatus>();
        var keys = new string[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            keys[i] = FormatStatusKey(values[i]);
        }

        return keys;
    }

    private static JsonObject ToIntMap(IReadOnlyDictionary<string, int> counts)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in counts)
        {
            obj[key] = value;
        }

        return obj;
    }

    private sealed class TypeAccumulator
    {
        public int Total { get; set; }
        public int Active { get; set; }
        public Dictionary<string, int> ByState { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> ByStatus { get; } = CreateZeroStatusCounts();
    }
}
