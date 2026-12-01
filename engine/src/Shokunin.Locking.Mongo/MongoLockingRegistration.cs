using Medallion.Threading;
using Medallion.Threading.MongoDB;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking.Mongo;

public static class MongoLockingRegistration
{
    /// <summary>
    /// Wires the deployment's lock substrate to the SAME MongoDB the data lives in (ADR-0021/0025):
    /// a Medallion <see cref="MongoDistributedSynchronizationProvider"/> over an <see cref="IMongoDatabase"/>
    /// built from the args, backing the statechart per-entity <see cref="IEntityLock"/> AND
    /// workflow-core's host-level <see cref="WorkflowCore.Interface.IDistributedLockProvider"/> off the
    /// SAME Medallion singleton -- mirrors <c>Shokunin.Locking.Postgres.PostgresLockingRegistration</c>.
    /// Chosen at the composition root, never auto-discovered. This default builds its own
    /// <see cref="MongoClient"/> for adapter self-containment; a deployment that already registers an
    /// <see cref="IMongoDatabase"/> elsewhere should reuse it instead of standing up a second client.
    /// </summary>
    public static IServiceCollection AddMongoLocking(
        this IServiceCollection services, string connectionString, string databaseName)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Mongo, typeof(IEntityLock));
        services.AddSingleton<IDistributedLockProvider>(_ =>
        {
            var database = new MongoClient(connectionString).GetDatabase(databaseName);
            return new MongoDistributedSynchronizationProvider(database);
        });
        services.AddSingleton<IEntityLock, DistributedLockEntityLock>();
        services.AddSingleton<WorkflowCore.Interface.IDistributedLockProvider>(
            sp => new WorkflowCoreDistributedLockProvider(sp.GetRequiredService<IDistributedLockProvider>()));
        return services;
    }
}
