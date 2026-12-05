using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Persistence.Sqlite;

/// <summary>
/// Single-process <see cref="IEntityLock"/> backed by one <see cref="SemaphoreSlim"/> per key.
/// Intended for single-node SQLite deployments (desktop apps, CLI tools, and single-instance hosts)
/// where all dispatches execute in one process.
/// </summary>
public sealed class SqliteEntityLock : IEntityLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _semaphores = new(StringComparer.Ordinal);

    public async Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Lock key is required.", nameof(key));
        }

        var semaphore = _semaphores.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        var acquired = await semaphore.WaitAsync(wait, ct).ConfigureAwait(false);
        if (!acquired)
        {
            throw new TimeoutException($"Could not acquire SQLite in-process entity lock '{key}' within {wait}.");
        }

        return new Handle(semaphore);
    }

    private sealed class Handle(SemaphoreSlim semaphore) : IEntityLockHandle
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
