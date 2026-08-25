using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

public class EntityIdTests
{
    [Theory]
    [InlineData("FEAT-1234")]
    [InlineData("a")]
    public void Accepts_a_domain_meaningful_id(string id) =>
        EntityId.Validate(id).IsSuccess.Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has/slash")]
    public void Rejects_an_unusable_id(string? id)
    {
        var result = EntityId.Validate(id);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void Rejects_an_id_longer_than_two_hundred_characters() =>
        EntityId.Validate(new string('a', 201)).IsSuccess.Should().BeFalse();

    [Fact]
    public void Accepts_an_id_of_exactly_two_hundred_characters() =>
        EntityId.Validate(new string('a', 200)).IsSuccess.Should().BeTrue();
}
