using System.Text.Json.Nodes;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// Selects a value from JSON workflow data using a path expression. Pluggable design: the app
/// registers which binding languages are available (see <see cref="IBinderRegistry"/>), and a
/// workflow definition declares which one it wants to use.
/// </summary>
public interface IPathBinder
{
    /// <summary>
    /// Selects a value from the workflow data using a path expression.
    /// </summary>
    /// <param name="data">The JSON workflow data.</param>
    /// <param name="expression">
    /// A path expression in this binder's language (e.g. JSONPath's <c>"$.order.total"</c> or
    /// JMESPath's <c>"order.total"</c>). If null or empty, returns the whole <paramref name="data"/>
    /// object (whole-object bind).
    /// </param>
    /// <returns>
    /// A <see cref="PathSelection"/> carrying whether the expression matched
    /// (<see cref="PathSelection.Found"/>) and the selected <see cref="JsonNode"/> (which is
    /// <see langword="null"/> both on a miss and when the matched JSON value is literally
    /// <c>null</c>).
    /// </returns>
    /// <remarks>
    /// Implementations differ in whether "path absent" and "path present but its JSON value is
    /// literally null" are distinguishable -- see <see cref="JsonPathBinder"/> (can distinguish via
    /// <see cref="PathSelection.Found"/>) vs. <see cref="JmesPathBinder"/> (collapses both to
    /// <see cref="PathSelection.Missing"/>; documented on its <see cref="JmesPathBinder.Select"/>).
    /// </remarks>
    PathSelection Select(JsonObject data, string? expression);
}
