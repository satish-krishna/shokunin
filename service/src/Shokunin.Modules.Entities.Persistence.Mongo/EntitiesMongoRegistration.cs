using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// The Mongo half of the Entities module's store split (ADR-0021): registers the store against the
/// shared IMongoDatabase the Mongo adapter already registered -- this method registers only the store
/// and its schema initializer, never the shared resource itself.
/// </summary>
public static class EntitiesMongoRegistration
{
    public static IServiceCollection AddEntitiesMongoPersistence(this IServiceCollection services)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Mongo, typeof(ICommandStore));

        services.AddSingleton<ICommandStore, MongoCommandStore>();

        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoCommandsSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));

        return services;
    }
}
