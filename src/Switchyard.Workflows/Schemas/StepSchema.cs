using System;
using System.Collections.Generic;
using System.Linq;
using NJsonSchema;

namespace Switchyard.Workflows.Schemas;

/// <summary>
/// Holds the input and output <see cref="JsonSchema"/>s (NJsonSchema) generated for one concrete
/// <c>Switchyard.Workflows.Steps.SchemaStep&lt;TInput, TOutput&gt;</c> subtype -- see
/// <see cref="IStepSchemaProvider"/>, which produces these.
/// </summary>
/// <remarks>
/// <para>
/// <b>v1 string-enum consistency assumption (THE CONSISTENCY RULE, task-9a-brief.md).</b>
/// <c>SchemaStep.WriteOutput</c> writes <c>TOutput</c> into the workflow's <c>JObject</c> via
/// <c>JObject.FromObject(output)</c> / <c>JToken.FromObject(output)</c> -- Newtonsoft's DEFAULT
/// serializer (<c>JsonSerializer.CreateDefault()</c>), with no explicit settings passed. That default
/// serializer emits an enum-typed property as its NUMERIC value, UNLESS the enum type (or the property)
/// itself carries a Newtonsoft <c>[JsonConverter(typeof(StringEnumConverter))]</c> attribute --
/// Newtonsoft's contract resolution honors a converter attribute regardless of the caller's serializer
/// settings, so a per-type/per-property attribute is enough even though <c>WriteOutput</c> passes no
/// settings at all.
/// </para>
/// <para>
/// <see cref="IStepSchemaProvider"/>'s generator is configured to treat EVERY enum as string-serialized
/// (a global Newtonsoft <c>StringEnumConverter</c> registered on the NJsonSchema generation settings --
/// the settings-level equivalent this pinned NJsonSchema version exposes for what older versions called
/// <c>DefaultEnumHandling = EnumHandling.String</c>), so <see cref="EnumValuesAt"/> ALWAYS returns an
/// enum's string names, never its numeric values. For that returned set to actually match what
/// <c>OutcomeFrom</c> reads back out at RUNTIME, the <c>TOutput</c> DTO's routing enum MUST be marked
/// <c>[JsonConverter(typeof(StringEnumConverter))]</c> -- this is a v1 CONTRACT on step DTOs that this
/// class documents but cannot detect or enforce (an unattributed enum still produces string values HERE
/// while the runtime emits a number for it -- a real mismatch outside this class's ability to catch;
/// Task 9b's exhaustiveness check is expected to guard against it separately). Reconciling numeric
/// enums is out of scope for v1.
/// </para>
/// </remarks>
public sealed class StepSchema
{
    /// <summary>Constructs the pair with the generated input and output schemas.</summary>
    public StepSchema(JsonSchema input, JsonSchema output)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
    }

    /// <summary>The schema generated from the step's <c>TInput</c> DTO.</summary>
    public JsonSchema Input { get; }

    /// <summary>The schema generated from the step's <c>TOutput</c> DTO.</summary>
    public JsonSchema Output { get; }

    private static readonly char[] InvalidLocationPathChars = { '*', '?', '[', ']', '(', ')' };

    /// <summary>
    /// Resolves a simple dotted JSONPath LOCATION (e.g. <c>"$.score.Decision"</c>, or without the
    /// leading <c>"$."</c>) against <see cref="Output"/> and returns the resolved property's enum
    /// values -- its string names, per this class's v1 string-enum assumption (see this class's
    /// remarks) -- if it names an enum-typed property. Returns null if the path does not resolve to any
    /// property, or resolves to a property that is not an enum.
    /// </summary>
    /// <remarks>
    /// Reimplements, locally and independently, the same simple-location grammar as
    /// <c>SchemaStep</c>'s private <c>ParseSimpleLocationPath</c> (dotted property segments only -- no
    /// filters/wildcards/array indexers) per task-9a-brief.md's instruction not to depend on that
    /// private method.
    /// </remarks>
    public IReadOnlyList<string>? EnumValuesAt(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var segments = ParseSimpleLocationPath(path);

        var current = Output.ActualSchema;
        JsonSchema? resolved = null;
        foreach (var segment in segments)
        {
            if (!current.ActualProperties.TryGetValue(segment, out var property))
            {
                return null;
            }

            resolved = property.ActualTypeSchema;
            current = resolved;
        }

        if (resolved is null || !resolved.IsEnumeration)
        {
            return null;
        }

        return resolved.Enumeration
            .Where(value => value is not null)
            .Select(value => value!.ToString()!)
            .ToList();
    }

    private static List<string> ParseSimpleLocationPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith('$'))
        {
            trimmed = trimmed[1..];
            if (trimmed.StartsWith('.'))
            {
                trimmed = trimmed[1..];
            }
        }

        if (trimmed.IndexOfAny(InvalidLocationPathChars) >= 0)
        {
            throw new InvalidOperationException(
                $"Path '{path}' is not a simple dotted location -- filters, wildcards, and array " +
                "indexers are not supported by EnumValuesAt.");
        }

        var segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new InvalidOperationException($"Path '{path}' does not name any property.");
        }

        return new List<string>(segments);
    }
}
