using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>
/// The Postgres half of the day-one module-store split (ADR-0021, ADR-0029): registers this
/// module's own <see cref="TriageDbContext"/> against the SAME physical database the EF/Postgres
/// adapter (<c>Shokunin.Persistence.Postgres.PostgresPersistenceRegistration.AddPostgresPersistence</c>)
/// points its own context at, plus <see cref="PgTriageDecisionStore"/> and its
/// <see cref="ISchemaInitializer"/>.
/// </summary>
public static class TriagePostgresRegistration
{
    /// <summary>
    /// Registers <see cref="TriageDbContext"/>, its <see cref="ISchemaInitializer"/>, and
    /// <see cref="PgTriageDecisionStore"/> as <see cref="ITriageDecisionStore"/>, scoped to match
    /// <see cref="TriageDbContext"/>'s own <c>AddDbContext</c> (scoped) lifetime.
    /// </summary>
    public static IServiceCollection AddTriagePostgresPersistence(
        this IServiceCollection services, string connectionString)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Postgres, typeof(ITriageDecisionStore));

        services.AddDbContext<TriageDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
        }));
        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<TriageDbContext>(
                sp.GetRequiredService<TriageDbContext>(), TriageSchema.ProbeTable));

        services.AddScoped<ITriageDecisionStore, PgTriageDecisionStore>();
        return services;
    }
}
