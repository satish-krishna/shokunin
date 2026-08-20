using System;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Builds and writes the run-spec FILE kata's real, frozen CLI contract requires: kata
/// v1.0.0 is invoked as <c>kata run &lt;run-spec-file&gt;</c> -- a positional path to a JSON (or
/// TOML) file, NOT flags. There is no <c>--task</c>/<c>--workdir</c>/<c>--skills</c>/
/// <c>--max-turns</c>/<c>--timeout</c> surface; kata's verbs are <c>run</c>/<c>validate</c>/
/// <c>init</c>/<c>catalog</c>/<c>bundle</c>. This class owns the run-spec's <c>schema = 1</c> JSON
/// shape so <see cref="InProcessKataLauncher"/> stays focused on process orchestration.</summary>
public static class KataRunSpecWriter
{
    /// <summary>Builds the run-spec JObject: <c>{ schema, name, task, workdir, skills, leash:
    /// { max_turns, timeout_secs } }</c>. <c>max_budget_usd</c> is deliberately OMITTED --
    /// it is optional in kata's schema and, if present, must be &gt; 0; <see cref="KataRunSpec"/>
    /// has no budget field to populate it from, so leaving it out (rather than sending an invalid
    /// zero) is the only correct choice.</summary>
    public static JObject BuildRunSpec(KataRunSpec spec, string workdir, string correlationKey)
    {
        // kata's validate rejects leash.max_turns < 1. Clamping to 1 (rather than publishing an
        // "error" outcome outright) is the choice made here: a caller-supplied MaxTurns of 0 (or
        // negative) is almost certainly a config oversight, not a deliberate "do not run" signal,
        // and a 1-turn kata run is still a well-defined, safe thing to attempt -- kata's own
        // validate remains the backstop for any other malformed spec.
        var maxTurns = spec.MaxTurns < 1 ? 1 : spec.MaxTurns;

        // Guard against a null Skills array (e.g. a hand-built KataRunSpec that never set it) --
        // serializing "skills": null would satisfy kata's JSON shape but is needless risk when an
        // empty array is just as valid and avoids an NRE in the JArray constructor below.
        var skills = spec.Skills ?? Array.Empty<string>();

        return new JObject
        {
            ["schema"] = 1,
            ["name"] = SanitizeName(correlationKey),
            ["task"] = spec.Task,
            ["workdir"] = workdir,
            ["skills"] = new JArray(skills),
            ["leash"] = new JObject
            {
                ["max_turns"] = maxTurns,
                ["timeout_secs"] = spec.TimeoutSecs,
            },
        };
    }

    /// <summary>kata requires a non-empty <c>name</c>; the correlation key
    /// (<c>"&lt;workflowInstanceId&gt;::&lt;stepId&gt;"</c>, see <c>KataLaunchStep</c>) is not
    /// guaranteed to be filesystem/slug-safe (it contains <c>::</c>). kata's exact character-set
    /// rule isn't vendored into this repo, so this is a conservative allow-list: letters, digits,
    /// hyphen, underscore -- anything else becomes a hyphen. Falls back to a fixed literal on the
    /// degenerate empty-after-sanitizing case so <c>name</c> is never blank.</summary>
    public static string SanitizeName(string correlationKey)
    {
        var sanitized = Regex.Replace(correlationKey ?? "", "[^A-Za-z0-9_-]", "-");
        return string.IsNullOrEmpty(sanitized) ? "kata-run" : sanitized;
    }

    /// <summary>Serializes the run-spec to <paramref name="filePath"/> and returns that same path,
    /// for a fluent call at the launcher's spawn site.</summary>
    public static string Write(KataRunSpec spec, string workdir, string correlationKey, string filePath)
    {
        var runSpec = BuildRunSpec(spec, workdir, correlationKey);
        File.WriteAllText(filePath, runSpec.ToString(Newtonsoft.Json.Formatting.Indented));
        return filePath;
    }
}
