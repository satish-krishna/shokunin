using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// An in-process <see cref="IEntityLock"/> test double: one <see cref="SemaphoreSlim"/> per key,
/// created lazily and shared for the lifetime of this singleton instance. Gives every "incidental"
/// dispatcher test (the ones that do not test lock DISTRIBUTION -- see
/// <c>DoubleLaunchSerializeTests</c> and <c>DispatcherLifecycleTests</c> for the real-Redis
/// coverage) the same mutual-exclusion semantics <see cref="StatechartDispatcher.Dispatch"/> now
/// requires, without spinning up a Redis container for every incidental test class.
/// </summary>
public sealed class InMemoryEntityLock : IEntityLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _semaphores = new();

    public async Task<IEntityLockHandle> Acquire(string key, TimeSpan ttl, TimeSpan wait, CancellationToken ct)
    {
        var semaphore = _semaphores.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        var acquired = await semaphore.WaitAsync(wait, ct).ConfigureAwait(false);
        if (!acquired)
            throw new TimeoutException($"Could not acquire in-memory entity lock '{key}' within {wait}.");

        return new Handle(semaphore);
    }

    private sealed class Handle : IEntityLockHandle
    {
        private readonly SemaphoreSlim _semaphore;
        public Handle(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public ValueTask DisposeAsync()
        {
            _semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
