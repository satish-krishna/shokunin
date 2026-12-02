using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Proves the host migrates every registered store at boot — all three EF contexts, not
/// just the one the composition root used to create by hand.</summary>
public class SchemaBootstrapTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task All_contexts_are_fully_migrated_after_boot()
    {
        _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();

        var statecharts = scope.ServiceProvider.GetRequiredService<StatechartDbContext>();
        (await statecharts.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await statecharts.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();

        var definitions = scope.ServiceProvider.GetRequiredService<DefinitionsDbContext>();
        (await definitions.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await definitions.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();

        var commands = scope.ServiceProvider.GetRequiredService<CommandsDbContext>();
        (await commands.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await commands.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
    }
}
