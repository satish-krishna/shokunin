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
/// <b>String-vs-numeric enum consistency (THE CONSISTENCY RULE, task-9a-brief.md).</b>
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
/// <see cref="IStepSchemaProvider"/>'s generator does NOT force string enums globally -- it HONORS each
/// DTO's own Newtonsoft enum serialization (see <c>StepSchemaProvider</c>'s remarks), so an enum property
/// generates a STRING-typed schema (<see cref="JsonObjectType.String"/>, string names in
/// <c>Enumeration</c>) when its DTO carries <c>[JsonConverter(typeof(StringEnumConverter))]</c>, and an
/// INTEGER-typed schema (numeric values in <c>Enumeration</c>) otherwise -- matching, in both cases,
/// what the RUNTIME actually emits. <see cref="EnumValuesForOutcome"/> and
/// <see cref="IsRoutingEnumStringSerialized"/> expose this distinction directly rather than silently
/// papering over it: a numeric-serialized routing enum is a real usable signal (Task 9b is expected to
/// REJECT it at load time -- exhaustiveness checking against numeric values is out of scope for v1 --
/// rather than mis-validate by comparing schema string names against a runtime number).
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
    /// Resolves a simple dotted JSONPath LOCATION taken as a path directly INTO <see cref="Output"/>
    /// (e.g. <c>"$.Decision"</c> for a <c>TOutput</c> whose routing property is <c>Decision</c>) and
    /// returns the resolved property's enum values if it names a STRING-serialized enum property (see
    /// this class's remarks); null if the path does not resolve to any property, resolves to a
    /// non-enum, or resolves to a NUMERIC-serialized enum.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This method takes <paramref name="path"/> as-is against <see cref="Output"/>'s root -- it does
    /// NOT know about a step's <c>OutputPath</c>. A step's actual <c>SchemaStep.OutcomeFrom</c> is
    /// evaluated by <c>SchemaStep.RunAsync</c> against the FULL post-output workflow document, AFTER
    /// <c>WriteOutput</c> has placed <c>TOutput</c> at <c>OutputPath</c> -- so for the canonical pattern
    /// (<c>OutputPath = "$.score"</c>, <c>OutcomeFrom = "$.score.Decision"</c>), passing
    /// <c>"$.score.Decision"</c> here resolves against the BARE <c>TOutput</c> schema (where
    /// <c>Decision</c> lives at the root, not nested under a <c>score</c> property) and returns null.
    /// Use <see cref="EnumValuesForOutcome"/> (which relativizes against a step's <c>OutputPath</c>
    /// first) for that case -- <see cref="EnumValuesForOutcome"/> is the method Task 9b calls.
    /// </para>
    /// <para>
    /// Reimplements, locally and independently, the same simple-location grammar as
    /// <c>SchemaStep</c>'s private <c>ParseSimpleLocationPath</c> (dotted property segments only -- no
    /// filters/wildcards/array indexers, bare <c>"$"</c> rejected) per task-9a-brief.md's instruction not
    /// to depend on that private method.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string>? EnumValuesAt(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var segments = ParseSimpleLocationPath(path);
        return StringEnumValuesAt(segments);
    }

    /// <summary>
    /// The method Task 9b calls. Resolves <paramref name="outcomeFrom"/> (in the same simple-location
    /// grammar as <see cref="EnumValuesAt"/>) the same way <c>SchemaStep.RunAsync</c> actually evaluates
    /// it at runtime: RELATIVE to <paramref name="outputPath"/>, because <c>WriteOutput</c> places
    /// <c>TOutput</c> at <paramref name="outputPath"/> BEFORE <c>OutcomeFrom</c> is read back out of the
    /// full document. For the canonical pattern (<c>outputPath = "$.score"</c>,
    /// <c>outcomeFrom = "$.score.Decision"</c>), this strips the <c>"$.score"</c> prefix and resolves
    /// <c>"Decision"</c> against <see cref="Output"/>'s root. When <paramref name="outputPath"/> is
    /// null/empty (the step merges its output at the document root instead of a nested location),
    /// <paramref name="outcomeFrom"/> is resolved directly against <see cref="Output"/> -- equivalent to
    /// <see cref="EnumValuesAt"/>.
    /// </summary>
    /// <returns>
    /// The enum's string names when <paramref name="outcomeFrom"/> resolves, within
    /// <paramref name="outputPath"/>'s region, to a STRING-serialized enum property. Null when
    /// <paramref name="outcomeFrom"/> falls OUTSIDE <paramref name="outputPath"/>'s region (it reads a
    /// field this step's output schema says nothing about -- correctly unvalidatable against this
    /// schema), when it does not resolve to any property, when it resolves to a non-enum, OR when it
    /// resolves to a NUMERIC-serialized enum (use <see cref="IsRoutingEnumStringSerialized"/> to tell
    /// that case apart from "no enum here at all" -- callers that need to REJECT a numeric routing enum
    /// rather than silently skip validating it should check that method).
    /// </returns>
    public IReadOnlyList<string>? EnumValuesForOutcome(string? outputPath, string outcomeFrom)
    {
        var relativeSegments = RelativizeOutcomePath(outputPath, outcomeFrom);
        return relativeSegments is null ? null : StringEnumValuesAt(relativeSegments);
    }

    /// <summary>
    /// Companion to <see cref="EnumValuesForOutcome"/>: tells a caller (Task 9b) whether the routing
    /// property <paramref name="outcomeFrom"/> resolves to (relative to <paramref name="outputPath"/>,
    /// same relativization as <see cref="EnumValuesForOutcome"/>) is an enum at all, and if so, whether
    /// it is genuinely STRING-serialized (matches runtime <c>OutcomeFrom</c> emission) or
    /// NUMERIC-serialized (does NOT match a string-based exhaustiveness check -- a v1 CONTRACT
    /// violation Task 9b is expected to reject at load time rather than silently mis-validate; see this
    /// class's remarks and <c>task-9a-brief.md</c>'s scope note that numeric-enum reconciliation is out
    /// of scope for v1).
    /// </summary>
    /// <returns>
    /// True if the resolved property is a string-serialized enum; false if it is a numeric-serialized
    /// enum; null if <paramref name="outcomeFrom"/> falls outside <paramref name="outputPath"/>'s
    /// region, does not resolve to any property, or resolves to a non-enum property (nothing enum-shaped
    /// to report on).
    /// </returns>
    public bool? IsRoutingEnumStringSerialized(string? outputPath, string outcomeFrom)
    {
        var relativeSegments = RelativizeOutcomePath(outputPath, outcomeFrom);
        if (relativeSegments is null)
        {
            return null;
        }

        var resolved = ResolveSchema(relativeSegments);
        if (resolved is null || !resolved.IsEnumeration)
        {
            return null;
        }

        return resolved.Type == JsonObjectType.String;
    }

    /// <summary>
    /// Splits <paramref name="outcomeFrom"/> into the path segments to resolve against
    /// <see cref="Output"/>'s root, relative to <paramref name="outputPath"/>: strips
    /// <paramref name="outputPath"/>'s segments as a prefix when set (returning null if
    /// <paramref name="outcomeFrom"/>'s segments are not literally prefixed by
    /// <paramref name="outputPath"/>'s -- including the case where they're equal, i.e.
    /// <paramref name="outcomeFrom"/> selects the whole <c>TOutput</c> object rather than a property
    /// within it), or returns <paramref name="outcomeFrom"/>'s segments unchanged when
    /// <paramref name="outputPath"/> is null/empty (root-merge case).
    /// </summary>
    private static IReadOnlyList<string>? RelativizeOutcomePath(string? outputPath, string outcomeFrom)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outcomeFrom);

        var outcomeFromSegments = ParseSimpleLocationPath(outcomeFrom);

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
        if (resolved is null || !resolved.IsEnumeration || resolved.Type != JsonObjectType.String)
        {
            return null;
        }

        return resolved.Enumeration
            .Where(value => value is not null)
            .Select(value => value!.ToString()!)
            .ToList();
    }

    /// <summary>Walks <paramref name="segments"/> against <see cref="Output"/>'s properties, dereferencing
    /// <c>$ref</c>s at each hop. Returns null if any segment does not resolve to a property.</summary>
    private JsonSchema? ResolveSchema(IReadOnlyList<string> segments)
    {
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

        return resolved;
    }

    /// <summary>
    /// Parses a simple dotted JSONPath location (e.g. <c>"$.order.decision"</c>) into its property
    /// segments. Mirrors <c>SchemaStep</c>'s private <c>ParseSimpleLocationPath</c> grammar AND error
    /// wording exactly (same order of checks: must start with <c>'$'</c>, bare <c>'$'</c> rejected with
    /// a directive message, filters/wildcards/array-indexer characters rejected, <c>'.'</c> required
    /// immediately after <c>'$'</c>) -- reimplemented locally per task-9a-brief.md's instruction not to
    /// depend on that private method, rather than diverging from it.
    /// </summary>
    private static List<string> ParseSimpleLocationPath(string path)
    {
        var trimmed = path.Trim();
        if (!trimmed.StartsWith('$'))
        {
            throw new InvalidOperationException(
                $"Path '{path}' is not a valid JSONPath location: it must start with '$'.");
        }

        trimmed = trimmed[1..];
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException(
                $"Path '{path}' selects the whole document. A bare '$' has no property to resolve " +
                "against a step's schema -- name a specific property instead.");
        }

        if (trimmed.IndexOfAny(InvalidLocationPathChars) >= 0)
        {
            throw new InvalidOperationException(
                $"Path '{path}' is not a simple JSONPath location -- filters, wildcards, and array " +
                "indexers are query constructs and are not valid locations here.");
        }

        if (trimmed[0] != '.')
        {
            throw new InvalidOperationException(
                $"Path '{path}' is not a valid JSONPath location: expected '.' after '$'.");
        }

        var segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new InvalidOperationException($"Path '{path}' does not name any property.");
        }

        return new List<string>(segments);
    }
}
