using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>
/// The Postgres half of the catalog's module-store split (ADR-0021, ADR-0029): registers the catalog's
/// own DefinitionsDbContext against the SAME physical database the EF/Postgres adapter points its own
/// context at, plus PgDefinitionStore and this context's ISchemaInitializer. Called explicitly from the
/// composition root, never through an auto-discovered IModule.
/// </summary>
public static class DefinitionsPostgresRegistration
{
    public static IServiceCollection AddDefinitionsPostgresPersistence(
        this IServiceCollection services, string connectionString)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Postgres, typeof(IDefinitionStore));

        services.AddDbContext<DefinitionsDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
        }));

        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<DefinitionsDbContext>(
                sp.GetRequiredService<DefinitionsDbContext>(), DefinitionsSchema.ProbeTable));

        services.AddScoped<IDefinitionStore, PgDefinitionStore>();
        return services;
    }
}
