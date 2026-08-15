using System;
using System.Collections.Generic;

namespace Switchyard.Workflows.Paths;

/// <summary>
/// Shared grammar for a "simple dotted JSONPath LOCATION": a bare property path made of
/// dot-separated segments after a leading <c>"$."</c> -- no filters, wildcards, or array indexers
/// (those are QUERY constructs, not locations), and no bare root <c>"$"</c> (a location must name at
/// least one property).
/// </summary>
/// <remarks>
/// <para>
/// Extracted per the final pre-merge review (Minor M-3): this exact grammar was independently
/// hand-implemented in three places -- <c>Switchyard.Workflows.Steps.SchemaStep</c>'s RUNTIME
/// <c>OutputPath</c> writer, <c>Switchyard.Workflows.Schemas.StepSchema</c>'s schema-property
/// resolver, and <c>Switchyard.Workflows.Loading.SwitchyardDefinitionLoader</c>'s LOAD-TIME
/// <c>outputPath</c> validator. All three now call <see cref="TryParse"/> for the shared
/// accept/reject DECISION, so a future grammar change (e.g. a newly-allowed character) cannot
/// silently drift between the load-time validator and the runtime writer -- exactly the
/// load-passes/runtime-throws split the review flagged as the real risk of leaving three
/// independent copies in place.
/// </para>
/// <para>
/// Each of the three call sites keeps constructing its OWN diagnostic wording from
/// <see cref="FailureReason"/> rather than a single hardcoded message string. This is deliberate: on
/// inspection, the three sites' existing messages were already NOT byte-identical before this
/// extraction (<c>SchemaStep</c> says "OutputPath", <c>StepSchema</c> says "Path"; the "selects the
/// whole document"/"invalid characters" explanations tell the caller different, context-appropriate
/// next steps). Sharing a single literal string would either break one of those sites' existing tests
/// or produce a misleading message at one of the call sites (e.g. telling a schema-resolution caller
/// to "use a null/empty OutputPath" makes no sense outside a write-location context). Sharing the
/// GRAMMAR -- the actual thing at risk of drifting -- while letting each site keep its own wording is
/// the correct scope for this extraction.
/// </para>
/// </remarks>
public static class SimpleLocationPathGrammar
{
    private static readonly char[] InvalidLocationPathChars = { '*', '?', '[', ']', '(', ')' };

    /// <summary>Why <see cref="TryParse"/> rejected a candidate location path.</summary>
    public enum FailureReason
    {
        /// <summary>Does not start with <c>'$'</c>.</summary>
        MissingDollarPrefix,

        /// <summary>Is exactly <c>"$"</c> (optionally whitespace-padded) -- selects the whole document, not a property.</summary>
        BareRoot,

        /// <summary>Contains a filter/wildcard/array-indexer character -- a query construct, not a location.</summary>
        InvalidCharacters,

        /// <summary>Has content after <c>'$'</c> that does not start with <c>'.'</c>.</summary>
        MissingDotAfterDollar,

        /// <summary>Parses to zero property segments (e.g. <c>"$."</c>).</summary>
        NoSegments,
    }

    /// <summary>
    /// Parses <paramref name="path"/> into its dotted property segments. Returns <c>false</c> (with
    /// <paramref name="failureReason"/> set and <paramref name="segments"/> empty) rather than
    /// throwing -- callers own their own diagnostic wording (see this type's remarks).
    /// </summary>
    public static bool TryParse(string path, out IReadOnlyList<string> segments, out FailureReason failureReason)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        segments = Array.Empty<string>();

        var trimmed = path.Trim();
        if (!trimmed.StartsWith('$'))
        {
            failureReason = FailureReason.MissingDollarPrefix;
            return false;
        }

        trimmed = trimmed[1..];
        if (trimmed.Length == 0)
        {
            failureReason = FailureReason.BareRoot;
            return false;
        }

        if (trimmed.IndexOfAny(InvalidLocationPathChars) >= 0)
        {
            failureReason = FailureReason.InvalidCharacters;
            return false;
        }

        if (trimmed[0] != '.')
        {
            failureReason = FailureReason.MissingDotAfterDollar;
            return false;
        }

        var parsedSegments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parsedSegments.Length == 0)
        {
            failureReason = FailureReason.NoSegments;
            return false;
        }

        segments = parsedSegments;
        failureReason = default;
        return true;
    }
}
