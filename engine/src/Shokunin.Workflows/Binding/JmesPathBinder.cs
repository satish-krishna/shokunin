using System.Text.Json.Nodes;
using Corvus.Text.Json;
using Corvus.Text.Json.JMESPath;
using CorvusJsonValueKind = Corvus.Text.Json.JsonValueKind;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// Binds input by selecting a value from workflow data using JMESPath expressions
/// (https://jmespath.org), via <c>Corvus.Text.Json.JMESPath</c>. Unlike JSONPath, JMESPath
/// supports projections (e.g. <c>"items[*].price"</c>) and built-in functions
/// (e.g. <c>"length(items)"</c>).
/// </summary>
/// <remarks>
/// Thread-safe and cached: <see cref="JMESPathEvaluator.Default"/> caches compiled expressions
/// internally and evaluates each call against its own pooled <see cref="JsonWorkspace"/>, so a
/// single registered singleton binder serves concurrent workflow steps safely without per-call
/// reparsing.
/// </remarks>
public class JmesPathBinder : IPathBinder
{
    /// <summary>
    /// Evaluates a JMESPath <paramref name="expression"/> against <paramref name="data"/>.
    /// </summary>
    /// <param name="data">The JSON workflow data.</param>
    /// <param name="expression">
    /// A JMESPath expression (e.g. <c>"order.total"</c>, <c>"items[*].price"</c>,
    /// <c>"length(items)"</c>). If null or empty, the whole <paramref name="data"/> object is
    /// returned (contract parity with <see cref="JsonPathBinder"/>'s whole-object bind).
    /// </param>
    /// <returns>
    /// <see cref="PathSelection.Match"/> with the selected value (or whole <paramref name="data"/>
    /// when <paramref name="expression"/> is null/empty), or <see cref="PathSelection.Missing"/> if
    /// the expression does not match anything or evaluates to JSON <c>null</c>.
    /// </returns>
    /// <remarks>
    /// <b>No-match contract:</b> Per the JMESPath spec, "path absent" and "path present with JSON
    /// <c>null</c>" both evaluate to JSON <c>null</c>. This binder collapses both to
    /// <see cref="PathSelection.Missing"/>, in contrast to <see cref="JsonPathBinder"/> which
    /// preserves the distinction via <see cref="PathSelection.Found"/>.
    /// </remarks>
    public PathSelection Select(JsonObject data, string? expression)
    {
        if (string.IsNullOrEmpty(expression))
        {
            return PathSelection.Match(data);
        }

        using var doc = CorvusJsonHelper.Parse(data);
        using var workspace = JsonWorkspace.Create();
        var root = doc.RootElement;
        var result = JMESPathEvaluator.Default.Search(expression, root, workspace);

        if (result.ValueKind is CorvusJsonValueKind.Null or CorvusJsonValueKind.Undefined)
        {
            return PathSelection.Missing;
        }

        return PathSelection.Match(CorvusJsonHelper.ToJsonNode(result));
    }
}
