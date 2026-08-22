using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Medallion.Threading;
using Shokunin.Locking;
using Shokunin.Statecharts.Locking;
using Xunit;

namespace Shokunin.Locking.Tests;

public class DistributedLockEntityLockTests
{
    // Minimal fakes over Medallion's abstractions — verify the adapter calls CreateLock(key),
    // AcquireAsync(wait), and that disposing the returned IEntityLockHandle disposes the inner handle.
    private sealed class FakeHandle : IDistributedSynchronizationHandle
    {
        public bool Disposed;
        public CancellationToken HandleLostToken => CancellationToken.None;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLock : IDistributedLock
    {
        private readonly FakeHandle _handle;
        public FakeLock(FakeHandle h) => _handle = h;
        public string Name => "x";
        public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            => ValueTask.FromResult<IDistributedSynchronizationHandle>(_handle);
        // Other IDistributedLock members throw NotImplementedException — unused by the adapter.
        public IDistributedSynchronizationHandle Acquire(TimeSpan? t = null, CancellationToken c = default) => throw new NotImplementedException();
        public IDistributedSynchronizationHandle? TryAcquire(TimeSpan t = default, CancellationToken c = default) => throw new NotImplementedException();
        public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan t = default, CancellationToken c = default) => throw new NotImplementedException();
    }

    private sealed class FakeProvider : IDistributedLockProvider
    {
        public FakeLock Lock = new(new FakeHandle());
        public string? LastName;
        public IDistributedLock CreateLock(string name) { LastName = name; return Lock; }
    }

    [Fact]
    public async Task Acquire_creates_the_lock_by_key_and_disposing_releases_the_inner_handle()
    {
        var provider = new FakeProvider();
        var entityLock = new DistributedLockEntityLock(provider);

        var handle = await entityLock.Acquire("feature:f1", TimeSpan.FromSeconds(5), CancellationToken.None);
        provider.LastName.Should().Be("feature:f1");

        await handle.DisposeAsync();
        ((FakeHandle)provider.Lock.AcquireAsync().Result).Disposed.Should().BeTrue();
    }
}
