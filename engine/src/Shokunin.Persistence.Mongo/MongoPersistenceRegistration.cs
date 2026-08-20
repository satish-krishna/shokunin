using Microsoft.Extensions.DependencyInjection;
using WorkflowCore.Interface; // AddWorkflow / UseMongoDB extension methods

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
/// A future task (Task 4 of the persistence-provider-rework plan) extends this method to also
/// register a <c>MongoEntityStore</c> -- the Mongo-backed <c>IEntityStore</c> implementation used
/// by domain modules (mirroring the EF/Postgres adapter's <c>EfEntityStore</c>). That registration
/// is deliberately NOT added yet; this method covers workflow-core persistence only.
/// </remarks>
public static class MongoPersistenceRegistration
{
    /// <summary>
    /// Registers workflow-core against Mongo (<c>options.UseMongoDB(connectionString,
    /// databaseName)</c>) and ensures <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/>
    /// has run, so the scoped JObject Bson serializer (ADR-0006) is in place before any workflow
    /// host touches Mongo.
    /// </summary>
    public static IServiceCollection AddMongoPersistence(
        this IServiceCollection services,
        string connectionString,
        string databaseName)
    {
        // Must run before the first Mongo persist -- see ScopedWorkflowDataSerialization's remarks
        // for why call order matters (it amends class maps in place, before they freeze).
        ScopedWorkflowDataSerialization.EnsureRegistered();

        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
        });

        return services;
    }
}
