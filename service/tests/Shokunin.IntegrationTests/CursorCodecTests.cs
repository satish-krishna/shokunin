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
    public void Encoding_is_url_safe()
    {
        // Cursors travel in a query string. '+' and '/' from standard base64 would need escaping and
        // are a classic source of "works in curl, breaks in the browser" bugs.
        var cursor = Cursor.Encode("fp", "ÿþý payload with spaces", "id/with/slashes");

        cursor.Should().NotContain("+").And.NotContain("/").And.NotContain("=");
    }
}
