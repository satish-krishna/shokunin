using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>A command id is a route segment and a Postgres column, so it carries both hazards an
/// entity id does: the 200-character cap the two providers disagree about, and a '/' that breaks
/// /v1/commands/{id}.</summary>
public class CommandIdTests
{
    [Theory]
    [InlineData("cmd-1234")]
    [InlineData("a")]
    public void Accepts_a_client_supplied_id(string id) =>
        CommandId.Validate(id).IsSuccess.Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has/slash")]
    public void Rejects_an_unusable_id(string? id)
    {
        var result = CommandId.Validate(id);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void Rejects_an_id_longer_than_two_hundred_characters() =>
        CommandId.Validate(new string('a', 201)).IsSuccess.Should().BeFalse();

    [Fact]
    public void Accepts_an_id_of_exactly_two_hundred_characters() =>
        CommandId.Validate(new string('a', 200)).IsSuccess.Should().BeTrue();

    [Fact]
    public void Names_itself_in_its_rejection_message() =>
        CommandId.Validate(null).Error!.Message.Should().Contain("command id");
}
