using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using System;
using WorkflowCore.Interface;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Wires workflow-core persistence onto PostgreSQL via <c>WorkflowCore.Persistence.PostgreSQL</c>'s
/// public <see cref="WorkflowOptions"/> extension (<c>UsePostgreSQL</c>) -- never a workflow-core
/// fork (CLAUDE.md's hard rule). This method owns persistence only: the engine's step-type
/// registry / binder / schema-provider singletons (<see cref="IBinderRegistry"/>,
/// <see cref="IStepSchemaProvider"/>, <see cref="IStepErrorPolicyStore"/>,
/// <see cref="IStepTypeRegistry"/>) are the caller's concern and are deliberately not registered
/// here, mirroring the non-Mongo half of <c>WorkflowsModule.Register</c>.
/// </summary>
/// <remarks>
/// Task 2 extends this method to also register the shared EF <c>DbContext</c> and
/// <c>EfEntityStore</c> for the statechart runtime's entity store -- keep this method and
/// <c>PostgresFixture</c> (in the test project) clean and reusable for that extension.
/// </remarks>
public static class PostgresPersistenceRegistration
{
    public static IServiceCollection AddPostgresPersistence(
        this IServiceCollection services, string connectionString, TimeSpan? pollInterval = null)
    {
        services.AddWorkflow(o =>
        {
            o.UsePostgreSQL(connectionString, canCreateDB: true, canMigrateDB: true);
            if (pollInterval.HasValue)
            {
                o.UsePollInterval(pollInterval.Value);
            }
        });

        // The shared EF store resource (ADR-0021) for the statechart runtime's IEntityStore, and
        // the EfEntityStore itself. Module persistence assemblies (Task 5) bind to this same
        // StatechartDbContext rather than opening their own connection.
        services.AddDbContext<StatechartDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
        }));
        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<StatechartDbContext>(
                sp.GetRequiredService<StatechartDbContext>(), StatechartSchema.ProbeTable));
        services.AddSingleton<IUniqueViolationClassifier, NpgsqlUniqueViolationClassifier>();
        services.AddScoped<IEntityStore, EfEntityStore>();

        return services;
    }
}
