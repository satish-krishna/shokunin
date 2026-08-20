using FluentAssertions;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class ScaffoldTests
{
    [Fact]
    public void Statecharts_assembly_is_referenced_and_builds()
    {
        typeof(Shokunin.Statecharts.AssemblyMarker).Assembly
            .GetName().Name.Should().Be("Shokunin.Statecharts");
    }
}
