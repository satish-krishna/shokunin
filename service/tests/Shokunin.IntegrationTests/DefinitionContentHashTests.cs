using FluentAssertions;
using Shokunin.Modules.Definitions.Domain;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The hash is what makes publish idempotent, which is what stops the boot seeder minting a
/// new version on every process start. So it gets facts of its own rather than being trusted because
/// it is "just SHA-256".</summary>
public class DefinitionContentHashTests
{
    [Fact]
    public void Identical_text_hashes_identically()
    {
        DefinitionContentHash.Of("{\"a\":1}").Should().Be(DefinitionContentHash.Of("{\"a\":1}"));
    }

    [Fact]
    public void Different_text_hashes_differently()
    {
        DefinitionContentHash.Of("{\"a\":1}").Should().NotBe(DefinitionContentHash.Of("{\"a\":2}"));
    }

    [Fact]
    public void Whitespace_is_significant_because_the_stored_text_is_verbatim()
    {
        // Deliberate: the catalog stores the raw bytes Slice 2 replays for a pinned entity, so
        // "same definition, reformatted" is a genuinely different definition, not a false positive.
        DefinitionContentHash.Of("{\"a\":1}").Should().NotBe(DefinitionContentHash.Of("{ \"a\": 1 }"));
    }

    [Fact]
    public void Hash_is_lowercase_hex_of_the_sha256_digest()
    {
        DefinitionContentHash.Of("")
            .Should().Be("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    }
}
