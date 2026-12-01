using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Persistence.EntityFramework.Services;
using WorkflowCore.Persistence.PostgreSQL;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Wires workflow-core persistence onto PostgreSQL via stock
/// <c>WorkflowCore.Persistence.EntityFramework</c> + <c>WorkflowCore.Persistence.PostgreSQL</c>'s
/// public <see cref="PostgresContextFactory"/> and <c>configureSerializer</c> hook (3.22.0) --
/// never a workflow-core fork (CLAUDE.md's hard rule). Registers
/// <see cref="WorkflowCoreJsonNodeSerializer.Configure"/> so <c>System.Text.Json.Nodes.JsonNode</c>
/// workflow data round-trips natively without double-escaping and with a strict
/// <c>ISerializationBinder</c> allow-list.
/// </summary>
/// <remarks>
/// Also registers <see cref="StatechartDbContext"/>, its <c>ISchemaInitializer</c>, and
/// <c>EfEntityStore</c> for the statechart runtime's entity store.
/// </remarks>
public static class PostgresPersistenceRegistration
{
    private const string WorkflowCoreSchemaName = "wfc";

    public static IServiceCollection AddPostgresPersistence(
        this IServiceCollection services, string connectionString, TimeSpan? pollInterval = null)
    {
        services.EnsureSinglePersistenceProvider(
            PersistenceProviderNames.Postgres,
            typeof(IEntityStore),
            typeof(IEntityQuery));

        services.AddWorkflow(o =>
        {
            o.UsePersistence(_ => new EntityFrameworkPersistenceProvider(
                new PostgresContextFactory(connectionString, WorkflowCoreSchemaName),
                canCreateDB: true,
                canMigrateDB: true,
                configureSerializer: WorkflowCoreJsonNodeSerializer.Configure));
            o.Services.AddTransient<IWorkflowPurger>(_ =>
                new WorkflowPurger(new PostgresContextFactory(connectionString, WorkflowCoreSchemaName)));

            if (pollInterval.HasValue)
            {
                o.UsePollInterval(pollInterval.Value);
            }
        });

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
        services.AddScoped<IEntityQuery, EfEntityQuery>();

        return services;
    }
}
