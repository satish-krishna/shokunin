using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Medallion.Threading;
using Shokunin.Locking;
using Xunit;

namespace Shokunin.Locking.Tests;

public class WorkflowCoreDistributedLockProviderTests
{
    // Minimal fakes over Medallion's abstractions, extended (vs. Task 3's DistributedLockEntityLockTests
    // fakes) so TryAcquireAsync tracks one holder per lock name and returns null while already held —
    // needed to exercise workflow-core's un-scoped, non-blocking AcquireLock/ReleaseLock contract.
    private sealed class FakeHandle : IDistributedSynchronizationHandle
    {
        private readonly ConcurrentDictionary<string, FakeHandle> _held;
        private readonly string _name;
        public bool Disposed;

        public FakeHandle(ConcurrentDictionary<string, FakeHandle> held, string name)
        {
            _held = held;
            _name = name;
        }

        public CancellationToken HandleLostToken => CancellationToken.None;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _held.TryRemove(_name, out _);
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            Disposed = true;
            _held.TryRemove(_name, out _);
        }
    }

    private sealed class FakeLock : IDistributedLock
    {
        private readonly ConcurrentDictionary<string, FakeHandle> _held;
        public FakeLock(ConcurrentDictionary<string, FakeHandle> held, string name)
        {
            _held = held;
            Name = name;
        }

        public string Name { get; }

        public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
        {
            var handle = new FakeHandle(_held, Name);
            if (_held.TryAdd(Name, handle)) return ValueTask.FromResult<IDistributedSynchronizationHandle?>(handle);
            return ValueTask.FromResult<IDistributedSynchronizationHandle?>(null);
        }

        // Other IDistributedLock members throw NotImplementedException — unused by the adapter.
        public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class StubProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, FakeHandle> _held = new();
        public IDistributedLock CreateLock(string name) => new FakeLock(_held, name);
    }

    [Fact]
    public async Task AcquireLock_is_true_once_then_false_while_held_then_reusable_after_release()
    {
        var provider = new StubProvider();          // in-memory: one holder per name at a time
        var wf = new WorkflowCoreDistributedLockProvider(provider);

        (await wf.AcquireLock("wf-1", default)).Should().BeTrue();
        (await wf.AcquireLock("wf-1", default)).Should().BeFalse();   // already held by this provider
        await wf.ReleaseLock("wf-1");
        (await wf.AcquireLock("wf-1", default)).Should().BeTrue();    // reusable after release
    }
}
