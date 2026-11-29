using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Builds and writes the run-spec FILE kata's real, frozen CLI contract requires: kata
/// v1.0.0 is invoked as <c>kata run &lt;run-spec-file&gt;</c> -- a positional path to a JSON (or
/// TOML) file, NOT flags. This class owns the run-spec's <c>schema = 1</c> JSON shape so
/// <see cref="InProcessKataLauncher"/> stays focused on process orchestration.</summary>
public static class KataRunSpecWriter
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    public static JsonObject BuildRunSpec(KataRunSpec spec, string workdir, string correlationKey)
    {
        var maxTurns = spec.MaxTurns < 1 ? 1 : spec.MaxTurns;
        var skills = spec.Skills ?? Array.Empty<string>();

        return new JsonObject
        {
            ["schema"] = 1,
            ["name"] = SanitizeName(correlationKey),
            ["task"] = spec.Task,
            ["workdir"] = workdir,
            ["skills"] = new JsonArray(skills.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["leash"] = new JsonObject
            {
                ["max_turns"] = maxTurns,
                ["timeout_secs"] = spec.TimeoutSecs,
            },
        };
    }

    public static string SanitizeName(string correlationKey)
    {
        var sanitized = Regex.Replace(correlationKey ?? "", "[^A-Za-z0-9_-]", "-");
        return string.IsNullOrEmpty(sanitized) ? "kata-run" : sanitized;
    }

    public static string Write(KataRunSpec spec, string workdir, string correlationKey, string filePath)
    {
        var runSpec = BuildRunSpec(spec, workdir, correlationKey);
        File.WriteAllText(filePath, runSpec.ToJsonString(IndentedOptions));
        return filePath;
    }
}
