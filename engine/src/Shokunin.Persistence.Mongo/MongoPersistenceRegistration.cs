using System;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface; // AddWorkflow / UseMongoDB / UsePollInterval extension methods

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Wires workflow-core's Mongo persistence provider plus this repo's scoped JObject serializer
/// (<see cref="ScopedWorkflowDataSerialization"/>) onto an <see cref="IServiceCollection"/> -- the
/// Mongo adapter's entry point for a host composition root. Mirrors the Mongo half of what
/// <c>Shokunin.Modules.Workflows.WorkflowsModule.Register</c> and
/// <c>Shokunin.Modules.Workflows.WorkflowsInitializer.StartAsync</c> did inline before this type
/// existed (see ADR-0021 / the persistence-provider-rework plan) -- extracted here so the engine
/// itself (<c>Shokunin.Workflows</c>) stays provider-agnostic.
/// </summary>
/// <remarks>
/// Also registers a shared <see cref="IMongoClient"/>/<see cref="IMongoDatabase"/> singleton pair
/// (Task 4 of the persistence-provider-rework plan) and binds <see cref="IEntityStore"/> to
/// <see cref="MongoEntityStore"/> against that shared database -- the Mongo-backed counterpart of the
/// EF/Postgres adapter's <c>EfEntityStore</c>. That <see cref="IMongoDatabase"/> singleton is the one
/// physical store resource later Mongo module persistence assemblies (Task 5) bind to rather than
/// opening their own connection. This client is separate from whatever <see cref="IMongoClient"/>
/// workflow-core's own <c>UseMongoDB(...)</c> call constructs internally for its persistence
/// provider -- both point at the same connection string/database name, but workflow-core does not
/// expose its internal client via this method's public API, and reaching into it would cross the
/// "public API only" line ADR-0002 draws.
/// </remarks>
public static class MongoPersistenceRegistration
{
    /// <summary>
    /// Registers workflow-core against Mongo (<c>options.UseMongoDB(connectionString,
    /// databaseName)</c>) and ensures <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/>
    /// has run, so the scoped JObject Bson serializer (ADR-0006) is in place before any workflow
    /// host touches Mongo. Also registers a shared <see cref="IMongoClient"/>/<see cref="IMongoDatabase"/>
    /// singleton pair and binds <see cref="IEntityStore"/> to <see cref="MongoEntityStore"/> against
    /// that shared database (see this class's remarks).
    /// </summary>
    /// <param name="pollInterval">
    /// Optional -- passed INTO the same <c>AddWorkflow(...)</c> callback <c>UseMongoDB</c> runs in,
    /// mirroring <c>PostgresPersistenceRegistration.AddPostgresPersistence</c>. workflow-core reads
    /// <see cref="WorkflowOptions"/> at <c>AddWorkflow</c> registration time, so a later, separate
    /// <c>services.AddWorkflow(o => o.UsePollInterval(...))</c> call at a caller's composition root
    /// would not compose with this one -- calling <c>AddWorkflow</c> twice is not a supported
    /// "merge the options" pattern (verified against the Postgres adapter's own pre-implementation
    /// spike, Task 2). Omit to accept workflow-core's own default poll interval.
    /// </param>
    public static IServiceCollection AddMongoPersistence(
        this IServiceCollection services,
        string connectionString,
        string databaseName,
        TimeSpan? pollInterval = null)
    {
        services.EnsureSinglePersistenceProvider(
            PersistenceProviderNames.Mongo,
            typeof(IEntityStore),
            typeof(IEntityQuery));

        // Must run before the first Mongo persist -- see ScopedWorkflowDataSerialization's remarks
        // for why call order matters (it amends class maps in place, before they freeze).
        ScopedWorkflowDataSerialization.EnsureRegistered();

        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
            if (pollInterval.HasValue)
            {
                options.UsePollInterval(pollInterval.Value);
            }
        });

        services.AddSingleton<IMongoClient>(_ => new MongoClient(connectionString));
        services.AddSingleton(sp => sp.GetRequiredService<IMongoClient>().GetDatabase(databaseName));
        services.AddSingleton<IEntityStore>(sp => new MongoEntityStore(sp.GetRequiredService<IMongoDatabase>()));
        services.AddSingleton<IEntityQuery>(sp => new MongoEntityQuery(sp.GetRequiredService<IMongoDatabase>()));

        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoStatechartSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));

        return services;
    }
}
