using System.Linq;
using Newtonsoft.Json;
using NJsonSchema;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartLoader
{
    public StatechartDefinition Load(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);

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

        if (def.DataSchema is not null)
        {
            JsonSchema schema;
            try { schema = JsonSchema.FromJsonAsync(def.DataSchema.ToString()).GetAwaiter().GetResult(); }
            catch (System.Exception ex) { throw new StatechartLoadException($"Definition 'dataSchema' is not a valid JSON Schema: {ex.Message}"); }

            // Load-time half of the guard convention (ADR-0017): reject a guard referencing a
            // field the dataSchema doesn't declare here, at Load(), rather than letting it reach
            // TransitionResolver where a typo'd field just never matches and silently falls
            // through to the default transition. GuardPathScanner is best-effort (simple
            // `data.<field>` references only), so this catches the common case, not every case.
            var declared = schema.ActualProperties.Keys;
            foreach (var (stateName, state) in def.States)
            foreach (var (evt, transitions) in state.On)
            foreach (var t in transitions)
            foreach (var field in GuardPathScanner.ReferencedDataFields(t.When))
                if (!declared.Contains(field))
                    throw new StatechartLoadException(
                        $"State '{stateName}' event '{evt}' guard references 'data.{field}', absent from dataSchema.properties.");
        }

        return def;
    }
}
