using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shokunin.Modules.Discovery.Transport;

/// <summary>
/// Converts <see cref="JsonObject"/> schemas to <see cref="Dictionary{TKey, TValue}"/> graphs so
/// OpenAPI 3.0 emits <c>"type": "object"</c> (generating <c>Record&lt;string, any&gt;</c> in
/// <c>@openapi-codegen/typescript</c>) instead of an empty schema (<c>void</c>).
/// </summary>
internal static class JsonSchemaWireConverter
{
    public static Dictionary<string, object?>? ToDictionary(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        var dict = new Dictionary<string, object?>(obj.Count);
        foreach (var (key, value) in obj)
        {
            dict[key] = ConvertNode(value);
        }

        return dict;
    }

    private static object? ConvertNode(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => ToDictionary(obj),
        JsonArray arr => ConvertArray(arr),
        JsonValue val => ConvertValue(val),
        _ => null,
    };

    private static object?[] ConvertArray(JsonArray arr)
    {
        var items = new object?[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            items[i] = ConvertNode(arr[i]);
        }

        return items;
    }

    private static object? ConvertValue(JsonValue val)
    {
        return val.GetValueKind() switch
        {
            JsonValueKind.String => val.GetValue<string>(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when val.TryGetValue<long>(out var l) => l,
            JsonValueKind.Number when val.TryGetValue<decimal>(out var m) => m,
            JsonValueKind.Number when val.TryGetValue<double>(out var d) => d,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => val.ToJsonString(),
        };
    }
}
