using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Persistence.Abstractions;

/// <summary>
/// Coordinates execution of all registered <see cref="ISchemaInitializer"/> instances at host boot.
/// Relational providers (such as PostgreSQL) acquire a deployment-wide distributed lock so concurrent
/// replicas serialize schema migrations; idempotent or single-process providers (MongoDB, FileSystem)
/// run initializers directly.
/// </summary>
public interface ISchemaBootstrapCoordinator
{
    Task ExecuteAsync(Func<CancellationToken, Task> runInitializers, CancellationToken ct);
}

/// <summary>
/// Default pass-through <see cref="ISchemaBootstrapCoordinator"/> for providers whose schema
/// initialization is idempotent server-side (MongoDB) or single-process (FileSystem).
/// </summary>
public sealed class DirectSchemaBootstrapCoordinator : ISchemaBootstrapCoordinator
{
    public Task ExecuteAsync(Func<CancellationToken, Task> runInitializers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runInitializers);
        return runInitializers(ct);
    }
}
