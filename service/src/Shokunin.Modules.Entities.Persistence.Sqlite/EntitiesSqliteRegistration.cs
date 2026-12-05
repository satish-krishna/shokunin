using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Sqlite;

namespace Shokunin.Modules.Entities.Persistence.Sqlite;

/// <summary>
/// Registers the SQLite persistence adapter for the Entities module's commands table (ADR-0021,
/// ADR-0029). Called explicitly from the composition root, never through an auto-discovered
/// <c>IModule</c>.
/// </summary>
public static class EntitiesSqliteRegistration
{
    public static IServiceCollection AddEntitiesSqlitePersistence(
        this IServiceCollection services, string connectionString)
    {
        var normalized = SqliteConnectionHelper.NormalizeConnectionString(connectionString);

        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Sqlite, typeof(ICommandStore));

        services.AddDbContext<SqliteCommandsDbContext>(o => o
            .UseSqlite(normalized, sqlite =>
            {
                sqlite.MigrationsAssembly(SqliteCommandsSchema.MigrationsAssembly);
                sqlite.MigrationsHistoryTable(SqliteCommandsSchema.HistoryTable);
            })
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance));

        services.AddScoped<ISchemaInitializer>(sp =>
            new SqliteSchemaInitializer<SqliteCommandsDbContext>(
                sp.GetRequiredService<SqliteCommandsDbContext>()));

        services.AddScoped<ICommandStore, SqliteCommandStore>();
        return services;
    }
}
