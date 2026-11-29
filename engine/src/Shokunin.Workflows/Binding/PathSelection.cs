using System.Text.Json.Nodes;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// Result of evaluating a path expression against a <see cref="JsonObject"/>.
/// Distinguishes a missing path (<see cref="Found"/> is <see langword="false"/>) from a matched
/// path whose JSON value is <c>null</c> (<see cref="Found"/> is <see langword="true"/> and
/// <see cref="Value"/> is <see langword="null"/>), because <see cref="System.Text.Json.Nodes"/>
/// represents JSON <c>null</c> as C# <see langword="null"/>.
/// </summary>
public readonly record struct PathSelection(bool Found, JsonNode? Value)
{
    /// <summary>No match (path absent, or JMESPath null-collapsed miss).</summary>
    public static PathSelection Missing => default;

    /// <summary>Matched a JSON value (which may itself be JSON <c>null</c>).</summary>
    public static PathSelection Match(JsonNode? value) => new(true, value);
}
