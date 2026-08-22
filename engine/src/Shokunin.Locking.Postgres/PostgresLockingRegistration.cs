using Medallion.Threading;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Locking;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking.Postgres;

public static class PostgresLockingRegistration
{
    /// <summary>
    /// Wires the deployment's lock substrate to the SAME Postgres the data lives in (ADR-0021/0025):
    /// Postgres advisory locks via Medallion, backing the statechart per-entity <see cref="IEntityLock"/>.
    /// Task 6 extends this to also back workflow-core's host-level lock. Chosen at the composition root,
    /// never auto-discovered.
    /// </summary>
    public static IServiceCollection AddPostgresLocking(this IServiceCollection services, string connectionString)
    {
        // Medallion multiplexes connections under the hood when given a connection string (its docs'
        // preferred mode). Singleton: the provider is thread-safe and stateless per acquisition.
        services.AddSingleton<IDistributedLockProvider>(
            _ => new PostgresDistributedSynchronizationProvider(connectionString));
        services.AddSingleton<IEntityLock, DistributedLockEntityLock>();
        services.AddSingleton<WorkflowCore.Interface.IDistributedLockProvider>(
            sp => new WorkflowCoreDistributedLockProvider(sp.GetRequiredService<Medallion.Threading.IDistributedLockProvider>()));
        return services;
    }
}
