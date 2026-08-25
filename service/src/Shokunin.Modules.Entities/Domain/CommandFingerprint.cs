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
/// </remarks>
public static class CommandFingerprint
{
    public static string Of(string entityId, string eventType, JObject? payload)
    {
        // A separator that cannot appear in an id (ResourceId rejects '/'), so ("a/b", "c") and
        // ("a", "b/c") cannot collide by concatenation.
        var canonical = payload is null ? "null" : JsonConvert.SerializeObject(Canonicalize(payload), Formatting.None);
        var material = $"{entityId}/{eventType}/{canonical}";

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
