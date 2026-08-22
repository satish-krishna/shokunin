using FluentAssertions;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 5's fold-in of Task 3's deferred minor: a plain unit test (no Postgres, no host) for
/// <see cref="ActivityConventions.BuildReference"/>/<see cref="ActivityConventions.TryParseReference"/>'s
/// round-trip, including the ':'-in-entity-id edge case <see cref="ActivityConventions.TryParseReference"/>'s
/// own remarks call out (<c>LastIndexOf(':')</c>, not the first) and the malformed/null/empty inputs
/// that must return false rather than throw.
/// </summary>
public class ActivityConventionsTests
{
    [Theory]
    [InlineData("f1", 0L)]
    [InlineData("f1", 3L)]
    [InlineData("tenant:a:f1", 7L)]
    public void BuildReference_and_TryParseReference_round_trip(string entityId, long launchEpoch)
    {
        var reference = ActivityConventions.BuildReference(entityId, launchEpoch);

        var ok = ActivityConventions.TryParseReference(reference, out var parsedEntityId, out var parsedEpoch);

        ok.Should().BeTrue();
        parsedEntityId.Should().Be(entityId);
        parsedEpoch.Should().Be(launchEpoch);
    }

    [Fact]
    public void BuildReference_prefixes_with_the_activity_reference_prefix()
    {
        ActivityConventions.BuildReference("f1", 3).Should().Be("activity:f1:3");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-activity-reference")]
    [InlineData("activity:")]
    [InlineData("activity:noepoch")]
    [InlineData("activity::3")]
    [InlineData("activity:f1:notanumber")]
    public void TryParseReference_returns_false_for_null_empty_or_malformed_references(string? reference)
    {
        // Only the boolean result is a contract here -- TryParseReference's out params are not
        // guaranteed to stay at their initial defaults on every false path (a reference with a
        // parseable entity id but an unparseable trailing epoch, e.g. "activity:f1:notanumber",
        // writes entityId before long.TryParse fails on the epoch), so this asserts only what the
        // contract actually promises: a malformed reference never returns true.
        var ok = ActivityConventions.TryParseReference(reference, out _, out _);

        ok.Should().BeFalse();
    }

    [Fact]
    public void TryParseReference_returns_false_for_null_and_leaves_defaults_untouched()
    {
        var ok = ActivityConventions.TryParseReference(null, out var entityId, out var epoch);

        ok.Should().BeFalse();
        entityId.Should().Be("");
        epoch.Should().Be(0);
    }
}
