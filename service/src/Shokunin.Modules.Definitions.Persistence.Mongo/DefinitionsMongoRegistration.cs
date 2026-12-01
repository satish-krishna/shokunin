using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo half of the catalog's module-store split (ADR-0021): registers the store against the
/// shared IMongoDatabase the Mongo adapter already registered — this method registers only the store
/// and its schema initializer, never the shared resource itself.
/// </summary>
public static class DefinitionsMongoRegistration
{
    public static IServiceCollection AddDefinitionsMongoPersistence(this IServiceCollection services)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Mongo, typeof(IDefinitionStore));

        services.AddSingleton<IDefinitionStore, MongoDefinitionStore>();

        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoDefinitionsSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));

        return services;
    }
}
