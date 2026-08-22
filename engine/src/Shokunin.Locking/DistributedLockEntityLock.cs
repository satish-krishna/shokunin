using System;
using System.Threading;
using System.Threading.Tasks;
using Medallion.Threading;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking;

/// <summary>
/// Adapts Medallion's <see cref="IDistributedLockProvider"/> to the statechart <see cref="IEntityLock"/>
/// port. Provider-agnostic: the concrete store (Postgres advisory, MongoDB) is chosen at the composition
/// root (ADR-0025). Lease lifetime/expiry/auto-extension is the provider's concern; the seq fence stays
/// the correctness backstop.
/// </summary>
public sealed class DistributedLockEntityLock : IEntityLock
{
    private readonly IDistributedLockProvider _provider;
    public DistributedLockEntityLock(IDistributedLockProvider provider) => _provider = provider;

    public async Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct)
    {
        // AcquireAsync throws TimeoutException if `wait` elapses without acquiring — matching the port.
        var handle = await _provider.CreateLock(key).AcquireAsync(wait, ct).ConfigureAwait(false);
        return new Handle(handle);
    }

    private sealed class Handle : IEntityLockHandle
    {
        private readonly IDistributedSynchronizationHandle _inner;
        public Handle(IDistributedSynchronizationHandle inner) => _inner = inner;
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
