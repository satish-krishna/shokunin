using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Reads the kata verdict convention (<c>&lt;workdir&gt;/result.json</c>, see the
/// kata-orchestration design doc) into a <see cref="JObject"/>. A missing file, a malformed
/// file, or a file whose top-level shape is not a JSON object is a DEFINED failure mode: this
/// returns null and reports why via <paramref name="error"/> -- it NEVER throws for any of
/// those cases and never blocks. <see cref="InProcessKataLauncher"/> maps a null result to the
/// "error" outcome; a workflow parked on a kata run must always be resumed with *some* outcome,
/// never left hanging on an unhandled exception in a background task nobody awaits.</summary>
public static class ResultJsonReader
{
    public static JObject? Read(string workdir, out string? error)
    {
        if (string.IsNullOrWhiteSpace(workdir))
        {
            error = "No workdir was provided to read result.json from.";
            return null;
        }

        var path = Path.Combine(workdir, "result.json");

        if (!File.Exists(path))
        {
            error = $"result.json not found at '{path}'.";
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"result.json at '{path}' could not be read: {ex.Message}";
            return null;
        }

        JToken token;
        try
        {
            token = JToken.Parse(text);
        }
        catch (JsonException ex)
        {
            error = $"result.json at '{path}' is not valid JSON: {ex.Message}";
            return null;
        }

        if (token is not JObject obj)
        {
            error = $"result.json at '{path}' must contain a JSON object at its root, found {token.Type}.";
            return null;
        }

        error = null;
        return obj;
    }
}
