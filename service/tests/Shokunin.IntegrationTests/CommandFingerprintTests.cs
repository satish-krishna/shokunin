using FluentAssertions;
using Newtonsoft.Json.Linq;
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
        var a = CommandFingerprint.Of("E1", "prd.approved", JObject.Parse("""{"note":"ok"}"""));
        var b = CommandFingerprint.Of("E1", "prd.approved", JObject.Parse("""{"note":"ok"}"""));

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_property_order()
    {
        // A proxy or a differently-configured serializer may reorder keys on a retry. Treating that as
        // a different request would 409 the exact retry idempotency exists to serve.
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"x":1,"y":2}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"y":2,"x":1}"""));

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_whitespace()
    {
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"x":1}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("{\n  \"x\" : 1\n}"));

        a.Should().Be(b);
    }

    [Fact]
    public void Ignores_nested_property_order_too()
    {
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"o":{"x":1,"y":2}}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"o":{"y":2,"x":1}}"""));

        a.Should().Be(b);
    }

    [Fact]
    public void Respects_array_order()
    {
        // Arrays are ordered by meaning; sorting them would make two genuinely different payloads
        // indistinguishable and let a reused key silently pass as a replay.
        var a = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"a":[1,2]}"""));
        var b = CommandFingerprint.Of("E1", "e", JObject.Parse("""{"a":[2,1]}"""));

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
        CommandFingerprint.Of("E1", "e", null).Should().NotBe(CommandFingerprint.Of("E1", "e", new JObject()));

    [Fact]
    public void Prevents_boundary_collision_when_event_type_contains_slash()
    {
        // Length-prefixing ensures no component's content can be mistaken for a boundary. Without it,
        // naive concatenation with "/" could collide: ("E1", "a/b", canonical) and ("E1", "a", "b/canonical")
        // would both produce "E1/a/b...". This test would have caught the original defect.
        var a = CommandFingerprint.Of("E1", "a/b", JObject.Parse("""{"x":1}"""));
        var b = CommandFingerprint.Of("E1", "a", JObject.Parse("""{"y":"b/c"}"""));

        a.Should().NotBe(b);
    }

    [Fact]
    public void Fits_the_stored_column() =>
        CommandFingerprint.Of("E1", "e", null).Length.Should().Be(64, "SHA-256 as lowercase hex");
}
