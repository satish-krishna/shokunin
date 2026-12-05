using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Sqlite;

namespace Shokunin.Modules.Definitions.Persistence.Sqlite;

/// <summary>
/// Registers the SQLite persistence adapter for the Definitions catalog module (ADR-0021, ADR-0029).
/// Called explicitly from the composition root, never through an auto-discovered <c>IModule</c>.
/// </summary>
public static class DefinitionsSqliteRegistration
{
    public static IServiceCollection AddDefinitionsSqlitePersistence(
        this IServiceCollection services, string connectionString)
    {
        var normalized = SqliteConnectionHelper.NormalizeConnectionString(connectionString);

        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Sqlite, typeof(IDefinitionStore));

        services.AddDbContext<SqliteDefinitionsDbContext>(o => o
            .UseSqlite(normalized, sqlite =>
            {
                sqlite.MigrationsAssembly(SqliteDefinitionsSchema.MigrationsAssembly);
                sqlite.MigrationsHistoryTable(SqliteDefinitionsSchema.HistoryTable);
            })
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance));

        services.AddScoped<ISchemaInitializer>(sp =>
            new SqliteSchemaInitializer<SqliteDefinitionsDbContext>(
                sp.GetRequiredService<SqliteDefinitionsDbContext>()));

        services.AddScoped<IDefinitionStore, SqliteDefinitionStore>();
        return services;
    }
}
