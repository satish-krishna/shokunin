using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Paths;

namespace Shokunin.Workflows.Schemas;

/// <summary>
/// One string-serialized enum field discovered on a step's output schema, pairing its simple
/// JSONPath relative to the step's output root (e.g. <c>"$.decision"</c>) with its allowed string
/// values for workflow builder outcome wiring.
/// </summary>
public sealed record StepOutputEnumField(string Path, IReadOnlyList<string> Values);

/// <summary>
/// Holds the input and output JSON Schema <see cref="JsonObject"/>s generated for one concrete
/// <c>Shokunin.Workflows.Steps.SchemaStep&lt;TInput, TOutput&gt;</c> subtype via .NET's built-in
/// <c>System.Text.Json.Schema.JsonSchemaExporter</c> -- see <see cref="IStepSchemaProvider"/>.
/// </summary>
public sealed class StepSchema
{
    /// <summary>Constructs the pair with the generated input and output schemas.</summary>
    public StepSchema(JsonObject input, JsonObject output)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
    }

    /// <summary>The JSON Schema generated from the step's <c>TInput</c> DTO.</summary>
    public JsonObject Input { get; }

    /// <summary>The JSON Schema generated from the step's <c>TOutput</c> DTO.</summary>
    public JsonObject Output { get; }

    /// <summary>
    /// Resolves a simple dotted JSONPath LOCATION taken as a path directly INTO <see cref="Output"/>
    /// (e.g. <c>"$.decision"</c>) and returns the resolved property's enum values if it names a
    /// STRING-serialized enum property; null if the path does not resolve to any property, resolves
    /// to a non-enum, or resolves to a NUMERIC-serialized enum.
    /// </summary>
    public IReadOnlyList<string>? EnumValuesAt(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var segments = ParseSimpleLocationPath(path);
        return StringEnumValuesAt(segments);
    }

    /// <summary>
    /// Resolves <paramref name="outcomeFrom"/> RELATIVE to <paramref name="outputPath"/> against
    /// <see cref="Output"/>. For <c>outputPath = "$.score"</c> and
    /// <c>outcomeFrom = "$.score.decision"</c>, strips <c>"$.score"</c> and resolves
    /// <c>"decision"</c> against <see cref="Output"/>'s root.
    /// </summary>
    public IReadOnlyList<string>? EnumValuesForOutcome(string? outputPath, string outcomeFrom)
    {
        var relativeSegments = RelativizeOutcomePath(outputPath, outcomeFrom);
        return relativeSegments is null ? null : StringEnumValuesAt(relativeSegments);
    }

    /// <summary>
    /// Companion to <see cref="EnumValuesForOutcome"/>: reports whether the resolved routing
    /// property is a string-serialized enum (<see langword="true"/>), a numeric-serialized enum
    /// (<see langword="false"/>), or not an enum / outside <paramref name="outputPath"/>'s region
    /// (<see langword="null"/>).
    /// </summary>
    public bool? IsRoutingEnumStringSerialized(string? outputPath, string outcomeFrom)
    {
        var relativeSegments = RelativizeOutcomePath(outputPath, outcomeFrom);
        if (relativeSegments is null)
        {
            return null;
        }

        var resolved = ResolveSchema(relativeSegments);
        if (resolved is null)
        {
            return null;
        }

        if (resolved[StepSchemaProvider.NumericEnumExtensionKey] is JsonValue flag
            && flag.GetValueKind() == JsonValueKind.True)
        {
            return false;
        }

        if (resolved["enum"] is not JsonArray enumValues)
        {
            return null;
        }

        var hasAnyNonNull = false;
        foreach (var item in enumValues)
        {
            if (item is null)
            {
                continue;
            }

            hasAnyNonNull = true;
            if (item is not JsonValue val || val.GetValueKind() != JsonValueKind.String)
            {
                return false;
            }
        }

        return hasAnyNonNull ? true : null;
    }

    /// <summary>
    /// Walks <see cref="Output"/> recursively (dereferencing internal <c>$ref</c> pointers while
    /// guarding against recursive cycles) and returns every string-serialized enum property's
    /// simple JSONPath relative to the step's output root (e.g. <c>"$.decision"</c>) alongside its
    /// allowed string values. Numeric-serialized enums (<c>x-numeric-enum</c>) are excluded.
    /// </summary>
    public IReadOnlyList<StepOutputEnumField> ExtractOutputEnumFields()
    {
        var results = new List<StepOutputEnumField>();
        var visitedRefs = new HashSet<string>(StringComparer.Ordinal);
        CollectEnumFields(Output, "$", visitedRefs, results);
        return results;
    }

    private void CollectEnumFields(
        JsonObject schema,
        string currentPath,
        HashSet<string> visitedRefs,
        List<StepOutputEnumField> results)
    {
        string? activeRef = null;
        if (schema["$ref"] is JsonValue refVal && refVal.GetValueKind() == JsonValueKind.String)
        {
            activeRef = refVal.GetValue<string>();
            if (!visitedRefs.Add(activeRef))
            {
                return;
            }
        }

        try
        {
            var deref = Dereference(schema);
            if (deref is null)
            {
                return;
            }

            if (currentPath != "$")
            {
                var enumValues = ExtractDirectStringEnumValues(deref);
                if (enumValues is not null)
                {
                    results.Add(new StepOutputEnumField(currentPath, enumValues));
                    return;
                }
            }

            var properties = FindProperties(deref);
            if (properties is null)
            {
                return;
            }

            foreach (var (propName, propNode) in properties)
            {
                if (propNode is JsonObject propSchema)
                {
                    CollectEnumFields(propSchema, $"{currentPath}.{propName}", visitedRefs, results);
                }
            }
        }
        finally
        {
            if (activeRef is not null)
            {
                visitedRefs.Remove(activeRef);
            }
        }
    }

    private static IReadOnlyList<string>? ExtractDirectStringEnumValues(JsonObject resolved)
    {
        if (resolved[StepSchemaProvider.NumericEnumExtensionKey] is JsonValue flag
            && flag.GetValueKind() == JsonValueKind.True)
        {
            return null;
        }

        if (resolved["enum"] is not JsonArray enumValues)
        {
            return null;
        }

        var values = new List<string>();
        foreach (var item in enumValues)
        {
            if (item is null)
            {
                continue;
            }

            if (item is not JsonValue val || val.GetValueKind() != JsonValueKind.String)
            {
                return null;
            }

            values.Add(val.GetValue<string>());
        }

        return values.Count > 0 ? values : null;
    }

    private static IReadOnlyList<string>? RelativizeOutcomePath(string? outputPath, string outcomeFrom)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outcomeFrom);

        if (!TryParseOutcomeFromLocation(outcomeFrom, out var outcomeFromSegments))
        {
            return null;
        }

        if (string.IsNullOrEmpty(outputPath))
        {
            return outcomeFromSegments;
        }

        var outputPathSegments = ParseSimpleLocationPath(outputPath);

        if (outcomeFromSegments.Count <= outputPathSegments.Count)
        {
            return null;
        }

        for (var i = 0; i < outputPathSegments.Count; i++)
        {
            if (!string.Equals(outputPathSegments[i], outcomeFromSegments[i], StringComparison.Ordinal))
            {
                return null;
            }
        }

        return outcomeFromSegments.Skip(outputPathSegments.Count).ToList();
    }

    private IReadOnlyList<string>? StringEnumValuesAt(IReadOnlyList<string> segments)
    {
        var resolved = ResolveSchema(segments);
        if (resolved is null)
        {
            return null;
        }

        if (resolved[StepSchemaProvider.NumericEnumExtensionKey] is JsonValue flag
            && flag.GetValueKind() == JsonValueKind.True)
        {
            return null;
        }

        if (resolved["enum"] is not JsonArray enumValues)
        {
            return null;
        }

        var result = new List<string>();
        foreach (var item in enumValues)
        {
            if (item is null)
            {
                continue;
            }

            if (item is not JsonValue val || val.GetValueKind() != JsonValueKind.String)
            {
                return null;
            }

            result.Add(val.GetValue<string>());
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Walks <paramref name="segments"/> against <see cref="Output"/>'s <c>properties</c>,
    /// dereferencing JSON Pointer <c>$ref</c>s at each hop. Returns null if any segment does not
    /// resolve to a property.
    /// </summary>
    private JsonObject? ResolveSchema(IReadOnlyList<string> segments)
    {
        var current = Dereference(Output);
        JsonObject? resolved = null;
        foreach (var segment in segments)
        {
            if (current is null)
            {
                return null;
            }

            var properties = FindProperties(current);
            if (properties is null || !properties.TryGetPropertyValue(segment, out var propNode) || propNode is not JsonObject propSchema)
            {
                return null;
            }

            resolved = Dereference(propSchema);
            current = resolved;
        }

        return resolved;
    }

    private JsonObject? FindProperties(JsonObject schema)
    {
        if (schema["properties"] is JsonObject props)
        {
            return props;
        }

        // Unwrap single non-null branch in anyOf/oneOf if present
        foreach (var keyword in new[] { "anyOf", "oneOf" })
        {
            if (schema[keyword] is JsonArray branches)
            {
                foreach (var branch in branches)
                {
                    if (branch is JsonObject branchObj)
                    {
                        var deref = Dereference(branchObj);
                        if (deref?["properties"] is JsonObject branchProps)
                        {
                            return branchProps;
                        }
                    }
                }
            }
        }

        return null;
    }

    private JsonObject? Dereference(JsonObject schema)
    {
        var current = schema;
        var hops = 0;
        while (current["$ref"] is JsonValue refVal
            && refVal.GetValueKind() == JsonValueKind.String
            && hops++ < 32)
        {
            var pointer = refVal.GetValue<string>();
            var target = ResolveJsonPointer(Output, pointer);
            if (target is null)
            {
                return null;
            }

            current = target;
        }

        return current;
    }

    private static JsonObject? ResolveJsonPointer(JsonObject root, string pointer)
    {
        if (pointer == "#")
        {
            return root;
        }

        if (!pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        JsonNode? current = root;
        foreach (var rawSegment in pointer[2..].Split('/'))
        {
            var segment = rawSegment.Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);

            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next))
            {
                current = next;
            }
            else if (current is JsonArray arr && int.TryParse(segment, out var idx) && idx >= 0 && idx < arr.Count)
            {
                current = arr[idx];
            }
            else
            {
                return null;
            }
        }

        return current as JsonObject;
    }

    private static bool TryParseOutcomeFromLocation(string outcomeFrom, out IReadOnlyList<string> segments)
    {
        var trimmed = outcomeFrom.Trim();
        var candidate = trimmed[0] == '$' ? outcomeFrom : "$." + trimmed;
        return SimpleLocationPathGrammar.TryParse(candidate, out segments, out _);
    }

    private static List<string> ParseSimpleLocationPath(string path)
    {
        if (!SimpleLocationPathGrammar.TryParse(path, out var segments, out var failureReason))
        {
            throw failureReason switch
            {
                SimpleLocationPathGrammar.FailureReason.MissingDollarPrefix => new InvalidOperationException(
                    $"Path '{path}' is not a valid JSONPath location: it must start with '$'."),
                SimpleLocationPathGrammar.FailureReason.BareRoot => new InvalidOperationException(
                    $"Path '{path}' selects the whole document. A bare '$' has no property to resolve " +
                    "against a step's schema -- name a specific property instead."),
                SimpleLocationPathGrammar.FailureReason.InvalidCharacters => new InvalidOperationException(
                    $"Path '{path}' is not a simple JSONPath location -- filters, wildcards, and array " +
                    "indexers are query constructs and are not valid locations here."),
                SimpleLocationPathGrammar.FailureReason.MissingDotAfterDollar => new InvalidOperationException(
                    $"Path '{path}' is not a valid JSONPath location: expected '.' after '$'."),
                _ => new InvalidOperationException($"Path '{path}' does not name any property."),
            };
        }

        return new List<string>(segments);
    }
}
