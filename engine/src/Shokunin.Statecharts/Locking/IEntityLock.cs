using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Locking;

/// <summary>
/// A distributed, per-key mutual-exclusion lock (Plan 3). Deliberately generic — it knows nothing of
/// entities or <c>seq</c> — so the later host-level cluster lock can reuse the same primitive. It
/// provides mutual exclusion only, NOT monotonic fencing tokens (single-instance Redis; Kleppmann):
/// correctness in the statechart runtime still rests on the <c>seq</c> fence, never on this lock.
/// </summary>
public interface IEntityLock
{
    /// <summary>
    /// Acquires the lock for <paramref name="key"/>, waiting up to <paramref name="wait"/> for a
    /// current holder to release. The lease self-expires after <paramref name="ttl"/> so a crashed
    /// holder cannot wedge the key forever. Throws <see cref="TimeoutException"/> if the wait elapses
    /// without acquiring.
    /// </summary>
    Task<IEntityLockHandle> Acquire(string key, TimeSpan ttl, TimeSpan wait, CancellationToken ct);
}
