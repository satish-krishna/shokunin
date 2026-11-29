using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Shokunin.Workflows.Paths;

/// <summary>
/// Writes a value at a simple dotted JSONPath location inside a <see cref="JsonObject"/>, creating
/// missing intermediate objects. Shared by <see cref="Steps.SchemaStep{TInput,TOutput}"/>'s
/// OutputPath write and the generic <c>waitFor</c> shape's EventData landing, so the one proven
/// write path is not duplicated. Grammar via <see cref="SimpleLocationPathGrammar"/>.
/// </summary>
internal static class LocationWriter
{
    public static void WriteAtPath(JsonObject root, string path, JsonNode? value)
    {
        var segments = ParseSimpleLocationPath(path);
        var current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            if (current[segment] is not JsonObject next)
            {
                next = new JsonObject();
                current[segment] = next;
            }
            current = next;
        }
        current[segments[^1]] = value?.Parent is not null ? value.DeepClone() : value;
    }

    // Body copied verbatim from SchemaStep.ParseSimpleLocationPath (same diagnostics, same grammar).
    private static List<string> ParseSimpleLocationPath(string path)
    {
        if (!SimpleLocationPathGrammar.TryParse(path, out var segments, out var failureReason))
        {
            throw failureReason switch
            {
                SimpleLocationPathGrammar.FailureReason.MissingDollarPrefix => new System.InvalidOperationException(
                    $"OutputPath '{path}' is not a valid JSONPath location: it must start with '$'."),
                SimpleLocationPathGrammar.FailureReason.BareRoot => new System.InvalidOperationException(
                    $"OutputPath '{path}' selects the whole document. Use a null/empty OutputPath " +
                    "instead of '$' to merge the output at root."),
                SimpleLocationPathGrammar.FailureReason.InvalidCharacters => new System.InvalidOperationException(
                    $"OutputPath '{path}' is not a simple JSONPath location -- filters, wildcards, and " +
                    "array indexers are query constructs and are not valid write targets. Use a simple " +
                    "dotted path such as '$.order.decision'."),
                SimpleLocationPathGrammar.FailureReason.MissingDotAfterDollar => new System.InvalidOperationException(
                    $"OutputPath '{path}' is not a valid JSONPath location: expected '.' after '$'."),
                _ => new System.InvalidOperationException($"OutputPath '{path}' does not name any property."),
            };
        }
        return new List<string>(segments);
    }
}
