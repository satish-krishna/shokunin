using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>
/// The Postgres half of the Entities module's store split (ADR-0021, ADR-0029): registers the module's
/// own CommandsDbContext against the SAME physical database the EF/Postgres adapter points its own
/// context at, plus PgCommandStore and this context's ISchemaInitializer. Called explicitly from the
/// composition root, never through an auto-discovered IModule.
/// </summary>
public static class EntitiesPostgresRegistration
{
    public static IServiceCollection AddEntitiesPostgresPersistence(
        this IServiceCollection services, string connectionString)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Postgres, typeof(ICommandStore));

        services.AddDbContext<CommandsDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
        }));

        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<CommandsDbContext>(
                sp.GetRequiredService<CommandsDbContext>(), CommandsSchema.ProbeTable));

        services.AddScoped<ICommandStore, PgCommandStore>();
        return services;
    }
}
