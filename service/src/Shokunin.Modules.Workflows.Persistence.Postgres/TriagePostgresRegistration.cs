using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Domain;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>
/// The Postgres half of the day-one module-store split (ADR-0021): registers this module's
/// <see cref="ITriageDecisionStore"/> against the shared <c>StatechartDbContext</c> the EF/Postgres
/// adapter (<c>Shokunin.Persistence.Postgres.PostgresPersistenceRegistration.AddPostgresPersistence</c>)
/// already registered -- this method registers only the store, never the shared resource itself.
/// </summary>
public static class TriagePostgresRegistration
{
    /// <summary>
    /// Registers <see cref="PgTriageDecisionStore"/> as <see cref="ITriageDecisionStore"/>, scoped
    /// to match <c>StatechartDbContext</c>'s own <c>AddDbContext</c> (scoped) lifetime.
    /// </summary>
    public static IServiceCollection AddTriagePostgresPersistence(this IServiceCollection services)
    {
        services.AddScoped<ITriageDecisionStore, PgTriageDecisionStore>();
        return services;
    }
}
