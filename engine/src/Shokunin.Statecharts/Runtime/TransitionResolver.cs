using Newtonsoft.Json.Linq;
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
    public TransitionDefinition? Resolve(StateDefinition state, string eventType, JObject data)
    {
        if (!state.On.TryGetValue(eventType, out var transitions)) return null;

        // Guard expressions are authored against a "data.<field>" root (see GuardPathScanner and
        // every guard example in ADR-0017), but `data` here is the entity's data payload itself --
        // it has no "data" property. Wrap it so `data.riskLevel` resolves the way every guard is
        // written, instead of silently failing to match (which would make a guarded transition
        // always fall through to its default, with no error). This wrap is a cross-seam
        // convention fixed by ADR-0017: DataSchemaValidator validates the same entity data
        // deliberately UNwrapped -- see the note there before changing either side.
        var context = new JObject { ["data"] = data };

        foreach (var t in transitions)
            if (t.When is null || IsTruthy(binder.Select(context, t.When)))
                return t;
        return null;
    }

    // A guard result must be the JSON literal `true` to satisfy the guard -- not "truthy" in the
    // general sense. A guard that resolves to null (path miss on a field that legitimately isn't
    // there yet), an absent value, or any non-boolean must NOT be treated as satisfied, or a typo'd
    // or not-yet-populated field would silently take a branch nobody wrote the guard to grant.
    private static bool IsTruthy(JToken? token) =>
        token is { Type: JTokenType.Boolean } && token.Value<bool>();
}
