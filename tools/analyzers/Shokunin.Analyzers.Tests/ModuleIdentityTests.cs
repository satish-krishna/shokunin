using FluentAssertions;
using Xunit;

namespace Shokunin.Analyzers.Tests;

/// <summary>SK0008's decision, isolated from Roslyn. The false-positive cases below are the reason this
/// rule needs its own identity notion at all: a naive "assembly A references assembly B" prefix rule
/// red-lights four legitimate assemblies on its first build.</summary>
public class ModuleIdentityTests
{
    [Theory]
    [InlineData("Shokunin.Modules.Workflows", "Workflows")]
    [InlineData("Shokunin.Modules.Definitions", "Definitions")]
    [InlineData("Shokunin.Modules.Definitions.Contracts", "Definitions")]
    [InlineData("Shokunin.Modules.Definitions.Persistence.Postgres", "Definitions")]
    [InlineData("Shokunin.Host", null)]
    [InlineData("Shokunin.SharedKernel", null)]
    [InlineData("Shokunin.Persistence.Postgres", null)]
    public void Module_identity_is_the_first_segment_after_the_module_prefix(string assembly, string? expected)
    {
        ModuleIdentity.ModuleOf(assembly).Should().Be(expected);
    }

    [Fact]
    public void A_provider_adapter_reaching_its_own_module_is_legal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Definitions.Persistence.Postgres",
            "Shokunin.Modules.Definitions").Should().BeFalse();
    }

    [Fact]
    public void A_module_reaching_another_modules_contracts_is_legal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions.Contracts").Should().BeFalse();
    }

    [Fact]
    public void A_module_reaching_another_modules_internals_is_illegal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions").Should().BeTrue();
    }

    [Fact]
    public void A_module_reaching_another_modules_provider_adapter_is_illegal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions.Persistence.Postgres").Should().BeTrue();
    }

    [Fact]
    public void A_non_module_assembly_is_out_of_jurisdiction_on_both_sides()
    {
        ModuleIdentity.IsIllegalReach("Shokunin.Host", "Shokunin.Modules.Definitions").Should().BeFalse();
        ModuleIdentity.IsIllegalReach("Shokunin.Modules.Workflows", "Shokunin.SharedKernel").Should().BeFalse();
    }
}
