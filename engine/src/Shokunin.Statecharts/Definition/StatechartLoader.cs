using System.Linq;
using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartLoader
{
    public StatechartDefinition Load(string json)
    {
        StatechartDefinition def;
        try { def = JsonConvert.DeserializeObject<StatechartDefinition>(json)
            ?? throw new StatechartLoadException("Definition JSON deserialized to null."); }
        catch (JsonException ex) { throw new StatechartLoadException($"Definition JSON is invalid: {ex.Message}"); }

        if (string.IsNullOrWhiteSpace(def.EntityType))
            throw new StatechartLoadException("Definition 'entityType' must be a non-empty string.");
        if (def.States.Count == 0)
            throw new StatechartLoadException("Definition must declare at least one state.");
        if (!def.States.ContainsKey(def.Initial))
            throw new StatechartLoadException($"Definition 'initial' state '{def.Initial}' is not a declared state.");

        foreach (var (stateName, state) in def.States)
        foreach (var (evt, transitions) in state.On)
        foreach (var t in transitions)
        {
            if (string.IsNullOrWhiteSpace(t.To))
                throw new StatechartLoadException($"State '{stateName}' event '{evt}' has a transition with no 'to'.");
            if (!def.States.ContainsKey(t.To))
                throw new StatechartLoadException($"State '{stateName}' event '{evt}' targets '{t.To}', which is not a declared state.");
        }

        return def;
    }
}
