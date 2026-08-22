using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Locking;

/// <summary>
/// A distributed, per-key mutual-exclusion lock (Plan 3). Deliberately generic — it knows nothing of
/// entities or <c>seq</c> — so the later host-level cluster lock can reuse the same primitive. It
/// provides mutual exclusion only, NOT monotonic fencing tokens (Kleppmann's critique of lock services
/// generally applies to Medallion's providers): correctness in the statechart runtime still rests on the
/// <c>seq</c> fence, never on this lock.
/// </summary>
public interface IEntityLock
{
    /// <summary>
    /// Acquires the lock for <paramref name="key"/>, waiting up to <paramref name="wait"/> for a current
    /// holder to release. Throws <see cref="TimeoutException"/> if the wait elapses without acquiring.
    /// Lease lifetime and expiry are managed by the underlying provider (auto-extended while held); a
    /// crashed holder's lease is reclaimed by the provider's own mechanism. Mutual exclusion only, NOT
    /// fencing tokens — correctness in the statechart runtime rests on the <c>seq</c> fence, never here.
    /// </summary>
    Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct);
}
