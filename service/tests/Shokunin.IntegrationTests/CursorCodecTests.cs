using System;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Shokunin.SharedKernel;
using Shokunin.Web;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The wire cursor's own facts. No database and no endpoint: the codec is a transport concern the
/// stores never see, so it is proven here in isolation and used by both list endpoints.
/// </summary>
public class CursorCodecTests
{
    [Fact]
    public void A_cursor_round_trips_its_key()
    {
        var cursor = Cursor.Encode("fp", "2026-01-01T00:00:00.0000000Z", "abc");

        var decoded = Cursor.Decode(cursor, "fp");

        decoded.IsSuccess.Should().BeTrue();
        decoded.Value.Should().Equal("2026-01-01T00:00:00.0000000Z", "abc");
    }

    [Fact]
    public void A_cursor_minted_under_one_filter_set_is_rejected_against_another()
    {
        // The fingerprint is what stops a client pasting a cursor from one filtered listing into a
        // differently filtered one and silently receiving a page with gaps in it.
        var cursor = Cursor.Encode("filters=type:kata", "2026-01-01T00:00:00.0000000Z", "abc");

        var decoded = Cursor.Decode(cursor, "filters=type:triage");

        decoded.IsSuccess.Should().BeFalse();
        decoded.Error!.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void A_malformed_cursor_is_a_validation_error_not_an_exception()
    {
        Cursor.Decode("not-base64-at-all!!", "fp").IsSuccess.Should().BeFalse();
        Cursor.Decode("", "fp").IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void A_cursor_from_a_future_format_version_is_rejected()
    {
        // The version byte exists so a later format change fails loudly on an old client's cursor
        // instead of being misread as a key.
        var forged = System.Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("""{"v":2,"k":["x"],"f":"fp"}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Cursor.Decode(forged, "fp").IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Encoding_is_url_safe_and_round_trips_at_every_padding_length()
    {
        // Cursors travel in a query string, where base64's '+', '/' and '=' all need escaping. The
        // classic bug is a cursor that works in curl and breaks in a browser.
        //
        // Written as a property over many inputs rather than as one fixture, deliberately. An earlier
        // version asserted url-safety against a single payload whose RAW base64 happened to contain
        // none of those three characters already, so it passed against an Encode that performed no
        // transformation at all. Varying the key length also walks every padding remainder, where one
        // fixture exercises only one of them.
        var rawContainedAnEscapable = false;

        for (var length = 1; length <= 40; length++)
        {
            var key = new string('k', length);
            var cursor = Cursor.Encode("fp", key, length.ToString());

            cursor.Should().MatchRegex("^[A-Za-z0-9_-]*$",
                $"a cursor of key length {length} must be url-safe");

            var decoded = Cursor.Decode(cursor, "fp");
            decoded.IsSuccess.Should().BeTrue($"a cursor of key length {length} must round-trip");
            decoded.Value.Should().Equal(key, length.ToString());

            // Re-derive what plain base64 WOULD have produced for this same envelope. If no iteration
            // ever produces one of the three characters, the loop above is not exercising the
            // transformation and this fact has quietly stopped proving anything -- which is exactly
            // how its predecessor failed. The assertion after the loop is the tripwire for that.
            var plain = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { v = 1, k = new[] { key, length.ToString() }, f = "fp" })));
            rawContainedAnEscapable |= plain.Contains('+') || plain.Contains('/') || plain.Contains('=');
        }

        rawContainedAnEscapable.Should().BeTrue(
            "no iteration produced a '+', '/' or '=' in plain base64, so this fact never exercised the "
            + "url-safe transformation it exists to prove");
    }
}
