using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shokunin.SharedKernel;

namespace Shokunin.Web;

/// <summary>
/// The opaque wire form of a keyset position. Lives at TRANSPORT, not in a persistence port: the
/// stores speak typed keyset positions and never see a cursor string.
/// </summary>
/// <remarks>
/// <para>
/// This placement is why no shared paging library exists. The engine cannot reference
/// Shokunin.SharedKernel (ADR-0001 keeps service concerns out of the engine), so a codec used by both
/// the engine's adapters and a service module would need a new project beneath both. Putting the wire
/// format where the wire is removes the need entirely.
/// </para>
/// <para>
/// The fingerprint is a caller-computed string identifying the filter set, sort field and direction a
/// cursor was minted under. Decode refuses a cursor whose fingerprint disagrees, which is what stops a
/// client from paginating a cursor into a different filter set and silently receiving pages with gaps.
/// </para>
/// </remarks>
public static class Cursor
{
    private const int Version = 1;

    public static string Encode(string fingerprint, params string[] key)
    {
        var json = JsonSerializer.Serialize(new Envelope(Version, key, fingerprint));
        return ToUrlSafe(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)));
    }

    public static Result<string[]> Decode(string? cursor, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(cursor))
            return Error.Validation("cursor is empty.");

        Envelope? envelope;
        try
        {
            var bytes = Convert.FromBase64String(FromUrlSafe(cursor));
            envelope = JsonSerializer.Deserialize<Envelope>(Encoding.UTF8.GetString(bytes));
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            // A malformed cursor is a bad REQUEST, never a 500. Caught narrowly by the two types this
            // decode path can actually produce -- invalid base64 (FormatException) or invalid JSON
            // (JsonException) -- rather than by a bare catch. Encoding.UTF8.GetString cannot throw
            // here: it uses replacement-character fallback by default, not an exception-throwing one.
            return Error.Validation("cursor is malformed.");
        }

        if (envelope is null)
            return Error.Validation("cursor is malformed.");

        if (envelope.V != Version)
            return Error.Validation("cursor was minted by an incompatible version and cannot be read.");

        if (envelope.F != fingerprint)
            return Error.Validation(
                "cursor was minted for a different filter, sort, or order and cannot be continued here.");

        return envelope.K ?? Array.Empty<string>();
    }

    private static string ToUrlSafe(string base64) =>
        base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string FromUrlSafe(string urlSafe)
    {
        var s = urlSafe.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '=');
    }

    private sealed record Envelope(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("k")] string[] K,
        [property: JsonPropertyName("f")] string F);
}
