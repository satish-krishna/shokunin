using System.Text.Json.Nodes;
using Corvus.Text.Json.JsonPath;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// Binds input by selecting a value from workflow data using RFC 9535 JSONPath expressions via
/// <c>Corvus.Text.Json.JsonPath</c>.
/// </summary>
public class JsonPathBinder : IPathBinder
{
    /// <summary>
    /// Evaluates a JSONPath <paramref name="expression"/> (e.g. <c>"$.order.total"</c>) against
    /// <paramref name="data"/> via <see cref="JsonPathEvaluator.Default"/>.
    /// </summary>
    /// <param name="data">The JSON workflow data.</param>
    /// <param name="expression">
    /// A JSONPath expression. If null or empty, the whole <paramref name="data"/> object is
    /// returned (whole-object bind).
    /// </param>
    /// <returns>
    /// <see cref="PathSelection.Match"/> with the selected node (or whole <paramref name="data"/>
    /// when <paramref name="expression"/> is null/empty), or <see cref="PathSelection.Missing"/> if
    /// the path does not exist in <paramref name="data"/>.
    /// </returns>
    /// <remarks>
    /// <b>Absent vs. present-null:</b> RFC 9535 JSONPath distinguishes "path absent" (0 matched
    /// nodes -&gt; <see cref="PathSelection.Missing"/>) from "path present with JSON null value"
    /// (1 matched null node -&gt; <c>PathSelection(Found: true, Value: null)</c>). This contrasts
    /// with <see cref="JmesPathBinder"/>, which collapses both cases to
    /// <see cref="PathSelection.Missing"/>.
    /// </remarks>
    public PathSelection Select(JsonObject data, string? expression)
    {
        if (string.IsNullOrEmpty(expression))
        {
            return PathSelection.Match(data);
        }

        using var doc = CorvusJsonHelper.Parse(data);
        var root = doc.RootElement;
        using var result = JsonPathEvaluator.Default.QueryNodes(expression, root);

        if (result.Count == 0)
        {
            return PathSelection.Missing;
        }

        if (result.Count > 1)
        {
            throw new JsonPathException(
                $"Path '{expression}' returned multiple nodes ({result.Count}).");
        }

        return PathSelection.Match(CorvusJsonHelper.ToJsonNode(result[0]));
    }
}
