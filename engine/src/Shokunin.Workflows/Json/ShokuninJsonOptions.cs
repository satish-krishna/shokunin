using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Shokunin.Workflows.Json;

/// <summary>
/// Shared, read-only <see cref="JsonSerializerOptions"/> for Shokunin's engine and step DTOs:
/// uniform <c>camelCase</c> property names and strict string-only enums (never numeric ordinals).
/// Both <see cref="Steps.SchemaStep{TInput, TOutput}"/> and
/// <see cref="Schemas.StepSchemaProvider"/> share <see cref="Default"/> so runtime serialization
/// and static schema inspection can never drift apart.
/// </summary>
public static class ShokuninJsonOptions
{
    /// <summary>
    /// Standard options for step input/output binding, step schema export, and internal JSON
    /// serialization: case-insensitive property reads, <c>camelCase</c> writes, and strict
    /// <c>camelCase</c> string-only enums (<c>allowIntegerValues: false</c>).
    /// </summary>
    public static JsonSerializerOptions Default { get; } = CreateDefault();

    /// <summary>
    /// Strict definition-loading options layered over <see cref="Default"/>: enables
    /// <see cref="JsonSerializerOptions.RespectNullableAnnotations"/> so required non-nullable
    /// properties marked with <see cref="JsonRequiredAttribute"/> reject both missing keys and
    /// explicit JSON <c>null</c>.
    /// </summary>
    public static JsonSerializerOptions DefinitionLoader { get; } = CreateDefinitionLoader();

    private static JsonSerializerOptions CreateDefault()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        };
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions CreateDefinitionLoader()
    {
        var options = new JsonSerializerOptions(Default)
        {
            RespectNullableAnnotations = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }
}
