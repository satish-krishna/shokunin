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
/// The structural proof for ADR-0021's one-store invariant (persistence-provider-rework Task 8):
/// the running, composed host resolves both shared-store ports -- <see cref="IEntityStore"/> and
/// <see cref="ITriageDecisionStore"/> -- to the EF/Postgres implementations, never the Mongo ones,
/// because the deployable (<c>Shokunin.Host</c>) references only the Postgres persistence
/// assemblies and its composition root (<c>Program.cs</c>) calls only
/// <c>AddPostgresPersistence</c>/<c>AddTriagePostgresPersistence</c> -- there is no runtime branch
/// that could resolve the Mongo implementations even though this TEST PROJECT also references the
/// Mongo persistence assemblies (for the direct-instantiation contract tests). If a future change
/// reintroduced auto-discovered provider persistence (an <c>IModule</c> picked up by
/// <c>ModuleDiscovery</c>), this test would start failing the moment both providers' assemblies
/// were in one process's <c>DependencyContext</c> -- exactly the two-backends-in-one-host bug this
/// task's controller ruling exists to prevent.
/// </summary>
public class OneStoreInvariantTests
{
    [Fact]
    public async Task Host_resolves_both_shared_store_ports_to_the_EF_Postgres_implementations()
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
