using System;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Hosting;
using Shokunin.Locking.Mongo;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Modules.Entities.Persistence.Mongo;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Mongo;

namespace Shokunin.Hosting.Persistence.Mongo;

/// <summary>
/// Extension methods wiring the complete MongoDB persistence and distributed-locking stack onto
/// <see cref="IShokuninBuilder"/>.
/// </summary>
public static class ShokuninMongoPersistenceExtensions
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    public static TBuilder UseMongoPersistence<TBuilder>(
        this TBuilder builder,
        string connectionString,
        string databaseName,
        TimeSpan? pollInterval = null)
        where TBuilder : IShokuninBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("MongoDB connection string is required.", nameof(connectionString));
        }

        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new InvalidOperationException(
                "Workflows:DatabaseName is required when the Mongo provider is selected.");
        }

        var services = builder.Services;
        services.AddMongoPersistence(connectionString, databaseName, pollInterval ?? DefaultPollInterval);
        services.AddDefinitionsMongoPersistence();
        services.AddEntitiesMongoPersistence();
        services.AddMongoLocking(connectionString, databaseName);
        services.AddSingleton<ISchemaBootstrapCoordinator, DirectSchemaBootstrapCoordinator>();

        return builder;
    }
}
