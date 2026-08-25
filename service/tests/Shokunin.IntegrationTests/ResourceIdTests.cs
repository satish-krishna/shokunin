using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Pins the exact message contract for the shared ResourceId guard through both wrappers,
/// ensuring regressions in message format are caught — not just substring presence.</summary>
public class ResourceIdTests
{
    [Fact]
    public void EntityId_null_produces_exact_message() =>
        EntityId.Validate(null).Error!.Message.Should().Be("An entity id is required.");

    [Fact]
    public void EntityId_exceeds_max_length_produces_exact_message() =>
        EntityId.Validate(new string('a', 201)).Error!.Message.Should()
            .Be("An entity id may be at most 200 characters.");

    [Fact]
    public void EntityId_contains_slash_produces_exact_message() =>
        EntityId.Validate("has/slash").Error!.Message.Should().Be("An entity id may not contain '/'.");

    [Fact]
    public void CommandId_null_produces_exact_message() =>
        CommandId.Validate(null).Error!.Message.Should().Be("A command id is required.");

    [Fact]
    public void CommandId_exceeds_max_length_produces_exact_message() =>
        CommandId.Validate(new string('a', 201)).Error!.Message.Should()
            .Be("A command id may be at most 200 characters.");

    [Fact]
    public void CommandId_contains_slash_produces_exact_message() =>
        CommandId.Validate("has/slash").Error!.Message.Should().Be("A command id may not contain '/'.");
}
