using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Persistence.EntityFramework.Services;
using WorkflowCore.Persistence.Sqlite;

namespace Shokunin.Persistence.Sqlite;

/// <summary>
/// Wires durable workflow-core persistence onto SQLite via stock
/// <c>WorkflowCore.Persistence.EntityFramework</c> + <c>WorkflowCore.Persistence.Sqlite</c>'s public
/// <see cref="SqliteContextFactory"/> and <c>configureSerializer</c> hook (3.22.0) -- never a
/// workflow-core fork (CLAUDE.md's hard rule). Registers
/// <see cref="WorkflowCoreJsonNodeSerializer.Configure"/> so <c>System.Text.Json.Nodes.JsonNode</c>
/// workflow data round-trips natively without double-escaping and with a strict
/// <c>ISerializationBinder</c> allow-list.
/// </summary>
/// <remarks>
/// Also registers <see cref="StatechartDbContext"/>, its <see cref="ISchemaInitializer"/>,
/// <see cref="EfEntityStore"/>, <see cref="EfEntityQuery"/>, and <see cref="SqliteEntityLock"/> for
/// single-process mutual exclusion.
/// </remarks>
public static class SqlitePersistenceRegistration
{
    public static IServiceCollection AddSqlitePersistence(
        this IServiceCollection services, string connectionString, TimeSpan? pollInterval = null)
    {
        var normalized = SqliteConnectionHelper.NormalizeConnectionString(connectionString);

        services.EnsureSinglePersistenceProvider(
            PersistenceProviderNames.Sqlite,
            typeof(IEntityStore),
            typeof(IEntityQuery),
            typeof(IEntityLock));

        var workflowContextFactory = new SqliteContextFactory(normalized);

        services.AddWorkflow(o =>
        {
            o.UsePersistence(_ => new EntityFrameworkPersistenceProvider(
                workflowContextFactory,
                canCreateDB: true,
                canMigrateDB: true,
                configureSerializer: WorkflowCoreJsonNodeSerializer.Configure));
            o.Services.AddTransient<IWorkflowPurger>(_ =>
                new WorkflowPurger(workflowContextFactory));

            if (pollInterval.HasValue)
            {
                o.UsePollInterval(pollInterval.Value);
            }
        });

        services.AddDbContext<StatechartDbContext>(o => o
            .UseSqlite(normalized, sqlite =>
            {
                sqlite.MigrationsAssembly(SqliteStatechartSchema.MigrationsAssembly);
                sqlite.MigrationsHistoryTable(SqliteStatechartSchema.HistoryTable);
            })
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance));

        services.AddScoped<ISchemaInitializer>(_ =>
            new WorkflowCoreSqliteSchemaInitializer(workflowContextFactory));
        services.AddScoped<ISchemaInitializer>(sp =>
            new SqliteSchemaInitializer<StatechartDbContext>(
                sp.GetRequiredService<StatechartDbContext>()));
        services.AddSingleton<IUniqueViolationClassifier, SqliteUniqueViolationClassifier>();
        services.AddScoped<IEntityStore, EfEntityStore>();
        services.AddScoped<IEntityQuery, EfEntityQuery>();
        services.AddSingleton<IEntityLock, SqliteEntityLock>();

        return services;
    }
}
