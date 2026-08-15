using Newtonsoft.Json.Linq;

namespace Switchyard.Workflows.Binding;

/// <summary>
/// Binds input by selecting a token from workflow data using JSONPath expressions, via
/// Newtonsoft.Json's built-in <see cref="JToken.SelectToken(string)"/> -- no external package, no
/// JSON string round-trip.
/// </summary>
public class JsonPathBinder : IPathBinder
{
    /// <summary>
    /// Evaluates a JSONPath <paramref name="expression"/> (e.g. <c>"$.order.total"</c>) against
    /// <paramref name="data"/> via <see cref="JToken.SelectToken(string)"/>.
    /// </summary>
    /// <param name="data">The JSON workflow data.</param>
    /// <param name="expression">
    /// A JSONPath expression. If null or empty, the whole <paramref name="data"/> object is
    /// returned (whole-object bind).
    /// </param>
    /// <returns>
    /// The selected token, the whole <paramref name="data"/> if <paramref name="expression"/> is
    /// null/empty, or null if the path does not exist in <paramref name="data"/>.
    /// </returns>
    /// <remarks>
    /// <b>Absent vs. present-null:</b> <c>SelectToken</c> distinguishes "path absent" (returns a
    /// real C# null) from "path present but its JSON value is literally null" (returns a non-null
    /// <see cref="JToken"/> of <see cref="JTokenType.Null"/>). This is the opposite of
    /// <see cref="JmesPathBinder"/>, which collapses both cases to a real C# null -- see its
    /// <see cref="JmesPathBinder.Select"/> XML doc for the contrast.
    /// </remarks>
    public JToken? Select(JObject data, string? expression)
    {
        // If no expression or empty expression, return whole object (whole-object bind).
        if (string.IsNullOrEmpty(expression))
        {
            return data;
        }

        // Newtonsoft's built-in JSONPath via SelectToken.
        return data.SelectToken(expression);
    }
}
