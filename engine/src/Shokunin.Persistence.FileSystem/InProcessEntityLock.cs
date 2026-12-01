using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// Single-process <see cref="IEntityLock"/> backed by one <see cref="SemaphoreSlim"/> per key.
/// Intended for local/desktop single-user hosts using Workflows + FileSystem persistence where all
/// dispatches run inside one process (not multi-node distributed locking).
/// </summary>
public sealed class InProcessEntityLock : IEntityLock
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
            throw new TimeoutException($"Could not acquire in-process entity lock '{key}' within {wait}.");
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
