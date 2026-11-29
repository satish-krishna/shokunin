using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corvus.Text.Json;
using CorvusJsonElement = Corvus.Text.Json.JsonElement;
using CorvusJsonValueKind = Corvus.Text.Json.JsonValueKind;

namespace Shokunin.Workflows.Binding;

/// <summary>
/// Zero-UTF16-string bridge between <see cref="JsonObject"/> and Corvus.Text.Json's
/// <see cref="ParsedJsonDocument{T}"/> for JSONPath and JMESPath evaluation.
/// </summary>
internal static class CorvusJsonHelper
{
    public static ParsedJsonDocument<CorvusJsonElement> Parse(JsonObject obj)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            obj.WriteTo(writer);
        }

        return ParsedJsonDocument<CorvusJsonElement>.Parse(buffer.WrittenMemory);
    }

    public static JsonNode? ToJsonNode(CorvusJsonElement element)
    {
        if (element.ValueKind is CorvusJsonValueKind.Null or CorvusJsonValueKind.Undefined)
        {
            return null;
        }

        return JsonNode.Parse(element.GetRawText());
    }
}
