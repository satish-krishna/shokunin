using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shokunin.Modules.Workflows.Infrastructure.Kata;

/// <summary>Reads the kata verdict convention (<c>&lt;workdir&gt;/result.json</c>) into a
/// <see cref="JsonObject"/>. A missing file, a malformed file, or a file whose top-level shape is
/// not a JSON object is a DEFINED failure mode: returns null and reports why via
/// <paramref name="error"/> -- never throws and never blocks.</summary>
public static class ResultJsonReader
{
    public static JsonObject? Read(string workdir, out string? error)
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

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            error = $"result.json at '{path}' is not valid JSON: {ex.Message}";
            return null;
        }

        if (node is not JsonObject obj)
        {
            var foundKind = node is null ? "Null" : node.GetValueKind().ToString();
            error = $"result.json at '{path}' must contain a JSON object at its root, found {foundKind}.";
            return null;
        }

        error = null;
        return obj;
    }
}
