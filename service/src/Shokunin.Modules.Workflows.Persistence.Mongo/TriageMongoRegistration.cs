using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>
/// The Mongo half of the day-one module-store split (ADR-0021): registers this module's
/// <see cref="ITriageDecisionStore"/> against the shared <c>IMongoDatabase</c> the Mongo adapter
/// (<c>Shokunin.Persistence.Mongo.MongoPersistenceRegistration.AddMongoPersistence</c>) already
/// registered -- this method registers only the store, never the shared resource itself.
/// </summary>
public static class TriageMongoRegistration
{
    /// <summary>
    /// Registers <see cref="MongoTriageDecisionStore"/> as <see cref="ITriageDecisionStore"/>,
    /// singleton to match the shared <c>IMongoDatabase</c>/<c>IMongoClient</c> singleton lifetime
    /// (the driver's own guidance: a long-lived, thread-safe handle).
    /// </summary>
    public static IServiceCollection AddTriageMongoPersistence(this IServiceCollection services)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Mongo, typeof(ITriageDecisionStore));

        services.AddSingleton<ITriageDecisionStore, MongoTriageDecisionStore>();

        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoTriageSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));

        return services;
    }
}
