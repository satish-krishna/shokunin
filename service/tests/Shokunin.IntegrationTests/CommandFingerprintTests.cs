using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Modules.Entities.Domain;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The fingerprint decides whether a replay is a true retry or a reused idempotency key, so what it
/// treats as "the same request" is a correctness property, not a hashing detail.
/// </summary>
public class CommandFingerprintTests
{
    [Fact]
    public void Is_stable_for_the_same_request()
    {
        var a = CommandFingerprint.Of("E1", "prd.approved", JsonNode.Parse("""{"note":"ok"}""")!.AsObject());
        var b = CommandFingerprint.Of("E1", "prd.approved", JsonNode.Parse("""{"note":"ok"}""")!.AsObject());

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_property_order()
    {
        // A proxy or a differently-configured serializer may reorder keys on a retry. Treating that as
        // a different request would 409 the exact retry idempotency exists to serve.
        var a = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"x":1,"y":2}""")!.AsObject());
        var b = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"y":2,"x":1}""")!.AsObject());

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_whitespace()
    {
        var a = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"x":1}""")!.AsObject());
        var b = CommandFingerprint.Of("E1", "e", JsonNode.Parse("{\n  \"x\" : 1\n}")!.AsObject());

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_nested_property_order_too()
    {
        var a = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"o":{"x":1,"y":2}}""")!.AsObject());
        var b = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"o":{"y":2,"x":1}}""")!.AsObject());

        a.Should().Be(b);
    }

    [Fact]
    public void Respects_array_order()
    {
        // Arrays are ordered by meaning; sorting them would make two genuinely different payloads
        // indistinguishable and let a reused key silently pass as a replay.
        var a = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"a":[1,2]}""")!.AsObject());
        var b = CommandFingerprint.Of("E1", "e", JsonNode.Parse("""{"a":[2,1]}""")!.AsObject());

        a.Should().NotBe(b);
    }

    [Fact]
    public void Differs_on_entity_id() =>
        CommandFingerprint.Of("E1", "e", null).Should().NotBe(CommandFingerprint.Of("E2", "e", null));

    [Fact]
    public void Differs_on_event_type() =>
        CommandFingerprint.Of("E1", "a", null).Should().NotBe(CommandFingerprint.Of("E1", "b", null));

    [Fact]
    public void Distinguishes_an_absent_payload_from_an_empty_one() =>
        CommandFingerprint.Of("E1", "e", null).Should().NotBe(CommandFingerprint.Of("E1", "e", new JsonObject()));

    [Fact]
    public void Framing_keeps_a_shifted_component_boundary_distinct()
    {
        // Under an unframed concatenation both of these collapse to the identical material
        // "E1xynull", so a fingerprint built by joining the components without framing would
        // answer one request with the other's stored outcome. The length prefixes keep them
        // apart: "3:E1x1:y4:null" against "2:E12:xy4:null".
        var a = CommandFingerprint.Of("E1x", "y", null);
        var b = CommandFingerprint.Of("E1", "xy", null);

        a.Should().NotBe(b);
    }

    [Fact]
    public void Fits_the_stored_column() =>
        CommandFingerprint.Of("E1", "e", null).Length.Should().Be(64, "SHA-256 as lowercase hex");

    [Fact]
    public void Golden_hash_preserves_relaxed_escaping_for_html_and_unicode_characters()
    {
        // Pins UnsafeRelaxedJsonEscaping: default STJ escaping would turn <, >, &, ', +, and
        // non-ASCII Greek letters into \uXXXX escapes, silently invalidating stored idempotency
        // fingerprints for replays containing HTML or Unicode characters.
        // Material: 2:E11:e37:{"html":"<a>&'b'+c","uni":"οδυσσευς"}
        var payload = JsonNode.Parse("""{"uni":"οδυσσευς","html":"<a>&'b'+c"}""")!.AsObject();

        CommandFingerprint.Of("E1", "e", payload)
            .Should().Be("be19e222e2e5ce3d7a605db70c55293a0f9872d308021d425d18362f31227d66");
    }
}
