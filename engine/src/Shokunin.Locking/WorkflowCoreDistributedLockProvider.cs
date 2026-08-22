using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Medallion.Threading;
using MedallionLockProvider = Medallion.Threading.IDistributedLockProvider;

namespace Shokunin.Locking;

/// <summary>
/// Backs workflow-core's host-level <see cref="WorkflowCore.Interface.IDistributedLockProvider"/> with the
/// SAME Medallion provider (hence the same store) as the statechart per-entity lock (ADR-0025). Non-blocking
/// try (TimeSpan.Zero): workflow-core polls, so a held instance simply reports "not mine right now".
/// Medallion auto-extends held locks, so no renewal loop is needed here.
/// </summary>
public sealed class WorkflowCoreDistributedLockProvider : WorkflowCore.Interface.IDistributedLockProvider
{
    private readonly MedallionLockProvider _provider;
    private readonly ConcurrentDictionary<string, IDistributedSynchronizationHandle> _held = new();

    public WorkflowCoreDistributedLockProvider(MedallionLockProvider provider) => _provider = provider;

    public async Task<bool> AcquireLock(string Id, CancellationToken cancellationToken)
    {
        var handle = await _provider.CreateLock(Id).TryAcquireAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        if (handle is null) return false;
        if (_held.TryAdd(Id, handle)) return true;
        await handle.DisposeAsync().ConfigureAwait(false); // lost a race with ourselves; release
        return false;
    }

    public async Task ReleaseLock(string Id)
    {
        if (_held.TryRemove(Id, out var handle)) await handle.DisposeAsync().ConfigureAwait(false);
    }

    public Task Start() => Task.CompletedTask;
    public Task Stop() => Task.CompletedTask;
}
