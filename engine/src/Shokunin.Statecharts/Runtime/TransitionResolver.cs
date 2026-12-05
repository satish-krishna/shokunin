using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// Picks the transition for an event: first-match-wins over the state's ordered transition list,
/// with an unconditional (no <c>when</c>) entry last acting as the default (ADR-0017). Order is
/// significant and is exactly the authored order -- there is no re-sorting by specificity.
/// </summary>
public sealed class TransitionResolver(IPathBinder binder)
{
    public static bool RequiresChildSummary(StateDefinition state, string eventType) =>
        state.On.TryGetValue(eventType, out var transitions)
        && transitions.Any(t => t.When is not null && t.When.Contains("children", StringComparison.Ordinal));

    public TransitionDefinition? Resolve(
        StateDefinition state,
        string eventType,
        JsonObject data,
        ChildSummary? children = null)
    {
        if (!state.On.TryGetValue(eventType, out var transitions)) return null;

        // Guard expressions are authored against a "data.<field>" root (see GuardPathScanner and
        // every guard example in ADR-0017), but `data` here is the entity's data payload itself --
        // it has no "data" property. Wrap a deep clone so `data.riskLevel` resolves cleanly without
        // mutating `data`'s parent pointer. This wrap is a cross-seam convention fixed by ADR-0017:
        // DataSchemaValidator validates the same entity data deliberately UNwrapped.
        // When a live child rollup is supplied, attach it under the sibling `children` root so
        // parent guards can inspect child counts without polluting `entity.Data`.
        var context = new JsonObject { ["data"] = data.DeepClone() };
        if (children is not null)
        {
            context["children"] = children.ToJsonObject();
        }

        foreach (var t in transitions)
            if (t.When is null || IsTruthy(binder.Select(context, t.When)))
                return t;
        return null;
    }

    // A guard result must be the JSON literal `true` to satisfy the guard -- not "truthy" in the
    // general sense.
    private static bool IsTruthy(PathSelection selection) =>
        selection.Found
        && selection.Value is JsonValue val
        && val.GetValueKind() == JsonValueKind.True;
}
