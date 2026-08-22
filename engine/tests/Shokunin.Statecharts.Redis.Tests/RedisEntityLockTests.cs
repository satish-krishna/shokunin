using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Statecharts.Locking;
using StackExchange.Redis;
using Xunit;

namespace Shokunin.Statecharts.Redis.Tests;

/// <summary>
/// Proves <see cref="RedisEntityLock"/> against a real Redis container (Testcontainers) -- the five
/// facts from the Plan 3 Task 1 brief: acquire/release round-trip, contention timeout, release-then-
/// reacquire, cross-key independence, and TTL self-expiry with compare-and-delete-by-token on the
/// stale handle. Each test uses a unique key so the class can run without cross-test contention.
/// </summary>
public sealed class RedisEntityLockTests : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);

    private readonly RedisFixture _fixture;
    private IConnectionMultiplexer _redis = null!;
    private RedisEntityLock _lock = null!;

    public RedisEntityLockTests(RedisFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _redis = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        _lock = new RedisEntityLock(_redis);
    }

    public Task DisposeAsync()
    {
        _redis.Dispose();
        return Task.CompletedTask;
    }

    private static string NewKey() => $"test-{Guid.NewGuid():N}";

    [Fact]
    public async Task Acquire_on_free_key_returns_handle_and_dispose_frees_it_for_immediate_reacquire()
    {
        var key = NewKey();

        var handle = await _lock.Acquire(key, Ttl, Wait, CancellationToken.None);
        await handle.DisposeAsync();

        // Freed immediately -- this should not need to wait out any part of `wait`.
        var second = await _lock.Acquire(key, Ttl, Wait, CancellationToken.None);
        await second.DisposeAsync();
    }

    [Fact]
    public async Task Second_acquire_on_held_key_throws_timeout_once_wait_elapses()
    {
        var key = NewKey();
        await using var first = await _lock.Acquire(key, Ttl, Wait, CancellationToken.None);

        Func<Task> act = () => _lock.Acquire(key, Ttl, Wait, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task After_first_handle_disposed_second_acquire_on_same_key_succeeds()
    {
        var key = NewKey();
        var first = await _lock.Acquire(key, Ttl, Wait, CancellationToken.None);
        await first.DisposeAsync();

        await using var second = await _lock.Acquire(key, Ttl, Wait, CancellationToken.None);
    }

    [Fact]
    public async Task Different_keys_never_contend()
    {
        var keyA = NewKey();
        var keyB = NewKey();

        var acquireA = _lock.Acquire(keyA, Ttl, Wait, CancellationToken.None);
        var acquireB = _lock.Acquire(keyB, Ttl, Wait, CancellationToken.None);

        await Task.WhenAll(acquireA, acquireB);

        await using var handleA = await acquireA;
        await using var handleB = await acquireB;

        handleA.Should().NotBeNull();
        handleB.Should().NotBeNull();
    }

    [Fact]
    public async Task Ttl_self_expiry_lets_second_acquire_succeed_and_stale_first_dispose_does_not_free_it()
    {
        var key = NewKey();
        var shortTtl = TimeSpan.FromSeconds(1);

        var first = await _lock.Acquire(key, shortTtl, Wait, CancellationToken.None);

        // Do NOT dispose `first` -- simulate a crashed holder. Wait past the TTL.
        await Task.Delay(shortTtl + TimeSpan.FromMilliseconds(500));

        var second = await _lock.Acquire(key, Ttl, Wait, CancellationToken.None);

        // The stale first handle's token no longer matches the key's current value (second holder's
        // token), so its release is a harmless no-op -- it must NOT free the second holder's lease.
        await first.DisposeAsync();

        var db = _redis.GetDatabase();
        var stillHeld = await db.KeyExistsAsync($"lock:{key}");
        stillHeld.Should().BeTrue();

        await second.DisposeAsync();
    }
}
