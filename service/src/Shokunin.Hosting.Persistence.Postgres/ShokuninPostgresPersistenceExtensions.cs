using System;
using System.Threading;
using System.Threading.Tasks;
using Medallion.Threading;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Hosting;
using Shokunin.Locking.Postgres;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;

namespace Shokunin.Hosting.Persistence.Postgres;

/// <summary>
/// Serializes schema initialization across concurrent replicas using a deployment-wide PostgreSQL
/// advisory lock (<see cref="LockName"/>).
/// </summary>
public sealed class PostgresSchemaBootstrapCoordinator : ISchemaBootstrapCoordinator
{
    public const string LockName = "shokunin-schema-bootstrap";

    private readonly string _connectionString;
    private readonly TimeSpan _acquireTimeout;

    public PostgresSchemaBootstrapCoordinator(string connectionString, TimeSpan? acquireTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("PostgreSQL connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _acquireTimeout = acquireTimeout ?? TimeSpan.FromSeconds(30);
    }

    public async Task ExecuteAsync(Func<CancellationToken, Task> runInitializers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runInitializers);

        // Explicit interface type is required so CreateLock(string) hashes the descriptive lock name
        // into a 64-bit Postgres advisory key.
        IDistributedLockProvider schemaLockProvider =
            new PostgresDistributedSynchronizationProvider(_connectionString);

        await using (await schemaLockProvider.CreateLock(LockName).AcquireAsync(_acquireTimeout, ct))
        {
            await runInitializers(ct);
        }
    }
}

/// <summary>
/// Extension methods wiring the complete PostgreSQL persistence, locking, and schema-bootstrap stack
/// onto <see cref="IShokuninBuilder"/>.
/// </summary>
public static class ShokuninPostgresPersistenceExtensions
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    public static TBuilder UsePostgresPersistence<TBuilder>(
        this TBuilder builder,
        string connectionString,
        TimeSpan? pollInterval = null,
        TimeSpan? schemaLockTimeout = null)
        where TBuilder : IShokuninBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("PostgreSQL connection string is required.", nameof(connectionString));
        }

        var services = builder.Services;
        services.AddPostgresPersistence(connectionString, pollInterval ?? DefaultPollInterval);
        services.AddDefinitionsPostgresPersistence(connectionString);
        services.AddEntitiesPostgresPersistence(connectionString);
        services.AddPostgresLocking(connectionString);
        services.AddSingleton<ISchemaBootstrapCoordinator>(
            _ => new PostgresSchemaBootstrapCoordinator(connectionString, schemaLockTimeout));

        return builder;
    }
}
