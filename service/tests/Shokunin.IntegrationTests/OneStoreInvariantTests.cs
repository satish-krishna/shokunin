using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The structural proof for ADR-0021's one-store invariant: <c>Program.cs</c> selects exactly ONE
/// persistence provider explicitly, in code, and this test asserts that the deployed default is
/// Postgres -- the running, composed host resolves both shared-store ports (<see cref="IEntityStore"/>
/// and <see cref="ITriageDecisionStore"/>) to the EF/Postgres implementations.
/// Both providers' assemblies are now referenced by <c>Shokunin.Host</c> so that
/// <c>HostComposition</c> can compose either, so the structural argument that used to back this
/// test -- that the Mongo implementations were unreachable because the deployable did not
/// reference them -- is gone. What it still catches is someone reintroducing auto-discovered
/// provider persistence (an <c>IModule</c> picked up by <c>ModuleDiscovery</c>), which would wire
/// two backends into one process the moment both providers' assemblies sat in one
/// <c>DependencyContext</c> -- exactly the bug explicit composition-root selection exists to
/// prevent.
/// </summary>
public class OneStoreInvariantTests
{
    [Fact]
    public async Task The_deployed_default_composes_the_EF_Postgres_stores()
    {
        var factory = new SkeletonAppFactory();
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            // CreateClient() triggers Program.Main's host build -- must happen before Services is
            // used, per SkeletonAppFactory's own remarks on env-var timing.
            _ = factory.CreateClient();

            using var scope = factory.Services.CreateScope();
            var entityStore = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var triageStore = scope.ServiceProvider.GetRequiredService<ITriageDecisionStore>();

            entityStore.Should().BeOfType<EfEntityStore>();
            triageStore.Should().BeOfType<PgTriageDecisionStore>();
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }
}
