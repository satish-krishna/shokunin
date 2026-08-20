using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Runtime;

public sealed class TransitionResolver(IPathBinder binder)
{
    public TransitionDefinition? Resolve(StateDefinition state, string eventType, JObject data)
    {
        if (!state.On.TryGetValue(eventType, out var transitions)) return null;

        // Guard expressions are authored against a "data.<field>" root (see GuardPathScanner and
        // every guard example in the statechart plan/spec), but `data` here is the entity's data
        // payload itself -- it has no "data" property. Wrap it so `data.riskLevel` resolves the
        // way every guard in the plan is written, instead of silently failing to match (which
        // would make a guarded transition always fall through to its default, with no error).
        var context = new JObject { ["data"] = data };

        foreach (var t in transitions)
            if (t.When is null || IsTruthy(binder.Select(context, t.When)))
                return t;
        return null;
    }

    private static bool IsTruthy(JToken? token) =>
        token is { Type: JTokenType.Boolean } && token.Value<bool>();
}
