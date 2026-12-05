using System;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Hosting;
using Shokunin.Modules.Definitions.Persistence.Sqlite;
using Shokunin.Modules.Entities.Persistence.Sqlite;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Sqlite;

namespace Shokunin.Hosting.Persistence.Sqlite;

/// <summary>
/// Extension methods wiring the complete single-file SQLite persistence, in-process locking,
/// durable WorkflowCore execution, and EF Core migration stack onto <see cref="IShokuninBuilder"/>.
/// </summary>
public static class ShokuninSqlitePersistenceExtensions
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    public static TBuilder UseSqlitePersistence<TBuilder>(
        this TBuilder builder,
        string connectionString,
        TimeSpan? pollInterval = null)
        where TBuilder : IShokuninBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var normalized = SqliteConnectionHelper.NormalizeConnectionString(connectionString);

        var services = builder.Services;
        services.AddSqlitePersistence(normalized, pollInterval ?? DefaultPollInterval);
        services.AddDefinitionsSqlitePersistence(normalized);
        services.AddEntitiesSqlitePersistence(normalized);
        services.AddSingleton<ISchemaBootstrapCoordinator, DirectSchemaBootstrapCoordinator>();

        return builder;
    }
}
