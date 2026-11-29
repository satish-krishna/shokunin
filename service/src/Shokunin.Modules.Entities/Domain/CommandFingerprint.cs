using System;
using System.Buffers;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Identifies "the same command submission" for idempotency: a replay whose fingerprint matches is a
/// true retry and returns the stored outcome, while one that differs is a reused idempotency key and
/// is rejected rather than answered with someone else's result.
/// </summary>
/// <remarks>
/// Hashed over CANONICAL JSON -- recursively key-sorted, whitespace-free, using
/// <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/> for exact parity with Newtonsoft's
/// string escaping -- rather than over the raw request bytes. Arrays are NOT sorted: their order
/// carries meaning. Components are length-prefixed (<c>{len}:{component}...</c>) so the encoding is
/// unambiguously injective regardless of component content.
/// </remarks>
public static class CommandFingerprint
{
    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Of(string entityId, string eventType, JsonObject? payload)
    {
        var canonical = payload is null ? "null" : CanonicalizeToJson(payload);

        var material = $"{entityId.Length}:{entityId}{eventType.Length}:{eventType}{canonical.Length}:{canonical}";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static string CanonicalizeToJson(JsonObject payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            WriteCanonical(writer, payload);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var prop in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Key);
                    WriteCanonical(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray arr:
                writer.WriteStartArray();
                foreach (var item in arr)
                {
                    WriteCanonical(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}
