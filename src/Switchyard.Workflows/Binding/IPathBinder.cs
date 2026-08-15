using Newtonsoft.Json.Linq;

namespace Switchyard.Workflows.Binding;

/// <summary>
/// Selects a value from JSON workflow data using a path expression. Pluggable design: the app
/// registers which binding languages are available (see <see cref="IBinderRegistry"/>), and a
/// workflow definition declares which one it wants to use.
/// </summary>
public interface IPathBinder
{
    /// <summary>
    /// Selects a token from the workflow data using a path expression.
    /// </summary>
    /// <param name="data">The JSON workflow data.</param>
    /// <param name="expression">
    /// A path expression in this binder's language (e.g. JSONPath's <c>"$.order.total"</c> or
    /// JMESPath's <c>"order.total"</c>). If null or empty, returns the whole <paramref name="data"/>
    /// object (whole-object bind).
    /// </param>
    /// <returns>
    /// The selected token, the whole <paramref name="data"/> if <paramref name="expression"/> is
    /// null/empty, or null if the expression does not match anything.
    /// </returns>
    /// <remarks>
    /// Implementations differ in whether "path absent" and "path present but its JSON value is
    /// literally null" are distinguishable -- see <see cref="JsonPathBinder"/> (can distinguish)
    /// vs. <see cref="JmesPathBinder"/> (collapses both to a real C# null; documented on its
    /// <see cref="JmesPathBinder.Select"/>).
    /// </remarks>
    JToken? Select(JObject data, string? expression);
}
