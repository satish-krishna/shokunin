using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Proves the host migrates every registered store at boot — both contexts, not just the
/// one the composition root used to create by hand.</summary>
public class SchemaBootstrapTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task Both_contexts_are_fully_migrated_after_boot()
    {
        _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();

        var statecharts = scope.ServiceProvider.GetRequiredService<StatechartDbContext>();
        (await statecharts.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await statecharts.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();

        var triage = scope.ServiceProvider.GetRequiredService<TriageDbContext>();
        (await triage.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await triage.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
    }
}
