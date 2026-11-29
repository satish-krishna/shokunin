using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corvus.Text.Json;
using Shokunin.Workflows.Json;
using CorvusJsonSchema = Corvus.Text.Json.Validator.JsonSchema;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartLoader
{
    private static readonly CorvusJsonSchema.Options OfflineOptions =
        new(allowFileSystemAndHttpResolution: false);

    private static readonly Lazy<CorvusJsonSchema> Draft202012MetaSchema = new(() =>
        CorvusJsonSchema.FromUri("https://json-schema.org/draft/2020-12/schema", OfflineOptions));

    public StatechartDefinition Load(string json)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);

        StatechartDefinition def;
        try
        {
            def = JsonSerializer.Deserialize<StatechartDefinition>(json, ShokuninJsonOptions.DefinitionLoader)
                ?? throw new StatechartLoadException("Definition JSON deserialized to null.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new StatechartLoadException($"Definition JSON is invalid: {ex.Message}");
        }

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
            var schemaText = def.DataSchema.ToJsonString();
            try
            {
                using var metaCollector = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Detailed);
                if (!Draft202012MetaSchema.Value.Validate(schemaText, metaCollector))
                {
                    var errors = metaCollector.EnumerateResults()
                        .Where(r => !r.IsMatch)
                        .Select(r => $"{r.GetDocumentEvaluationLocationText()} {r.GetMessageText()}".Trim())
                        .Distinct()
                        .ToList();
                    throw new StatechartLoadException(
                        $"Definition 'dataSchema' is not a valid JSON Schema: {string.Join("; ", errors)}");
                }

                _ = CorvusJsonSchema.FromText(
                    schemaText,
                    canonicalUri: $"urn:shokunin:data-schema:{Guid.NewGuid():N}",
                    options: OfflineOptions);
            }
            catch (StatechartLoadException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new StatechartLoadException($"Definition 'dataSchema' is not a valid JSON Schema: {ex.Message}");
            }

            // Load-time half of the guard convention (ADR-0017): reject a guard referencing a
            // field the dataSchema doesn't declare here, at Load(), rather than letting it reach
            // TransitionResolver where a typo'd field just never matches and silently falls
            // through to the default transition.
            var declared = new HashSet<string>(StringComparer.Ordinal);
            if (def.DataSchema["properties"] is JsonObject props)
            {
                foreach (var (key, _) in props)
                {
                    declared.Add(key);
                }
            }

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
