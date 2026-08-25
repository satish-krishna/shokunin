using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Identifies "the same command submission" for idempotency: a replay whose fingerprint matches is a
/// true retry and returns the stored outcome, while one that differs is a reused idempotency key and
/// is rejected rather than answered with someone else's result.
/// </summary>
/// <remarks>
/// Hashed over CANONICAL JSON -- recursively key-sorted, whitespace-free -- rather than over the raw
/// request bytes. A proxy or a differently-configured serializer that reorders keys or reflows
/// whitespace would otherwise make an identical retry look like different work, and an idempotency
/// mechanism that fails on the exact retry it exists to serve is worse than none.
/// Arrays are NOT sorted: their order carries meaning, and sorting them would make two genuinely
/// different payloads share a fingerprint, which is the failure that actually loses data.
/// Components are length-prefixed (format: {len}:{component}...) so that no component's content can
/// be mistaken for a boundary, making the encoding unambiguously injective regardless of what
/// characters any component contains. Canonical JSON is self-delimiting (always starts with { or is
/// exactly "null"), so a collision from naive delimiter-based encoding would be unconstructible; the
/// length-prefix framing is used anyway so that correctness does not rest on that structural argument.
/// Numeric formatting (1 vs 1.0) and Unicode normalization form are not normalized, so two payloads
/// a human might consider "the same request" can still differ.
/// </remarks>
public static class CommandFingerprint
{
    public static string Of(string entityId, string eventType, JObject? payload)
    {
        var canonical = payload is null ? "null" : JsonConvert.SerializeObject(Canonicalize(payload), Formatting.None);

        // Length-prefix each component so that no component's content can be mistaken for a boundary.
        // This makes the encoding provably injective: two distinct (entityId, eventType, payload)
        // triples cannot produce the same material string.
        var material = $"{entityId.Length}:{entityId}{eventType.Length}:{eventType}{canonical.Length}:{canonical}";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static JToken Canonicalize(JToken token) => token switch
    {
        JObject o => new JObject(
            o.Properties()
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new JProperty(p.Name, Canonicalize(p.Value)))),
        JArray a => new JArray(a.Select(Canonicalize)),
        _ => token,
    };
}
