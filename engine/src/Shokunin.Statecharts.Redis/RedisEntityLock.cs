using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Locking;
using StackExchange.Redis;

namespace Shokunin.Statecharts.Redis;

/// <summary>
/// Single-instance Redis per-key lock (Plan 3): `SET key token NX PX ttl` to acquire, a Lua
/// compare-and-delete to release. NOT multi-master Redlock — no independent masters run yet, so
/// Redlock's ceremony buys nothing, and Redlock provides no fencing token regardless (Kleppmann); the
/// statechart runtime's `seq` fence is the fencing token. Mutual exclusion only.
/// </summary>
public sealed class RedisEntityLock : IEntityLock
{
    // Release only if we still own the lease: prevents freeing a lease that already TTL-expired and was
    // re-taken by another holder.
    private const string ReleaseScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    // The port dropped the per-call ttl (madelson's DistributedLock manages lease/expiry itself; a
    // per-call ttl is meaningless there). This file is deleted in Task 8 regardless -- a fixed internal
    // lease keeps this throwaway implementation compiling and behaving in the meantime.
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    private readonly IConnectionMultiplexer _redis;
    public RedisEntityLock(IConnectionMultiplexer redis) => _redis = redis;

    public async Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct)
    {
        var db = _redis.GetDatabase();
        var redisKey = (RedisKey)$"lock:{key}";
        var token = (RedisValue)Guid.NewGuid().ToString("N"); // unique per acquisition; released only by the holder that set it
        var giveUp = DateTime.UtcNow + wait;

        while (true)
        {
            if (await db.StringSetAsync(redisKey, token, LeaseDuration, When.NotExists).ConfigureAwait(false))
                return new Handle(db, redisKey, token);

            if (DateTime.UtcNow >= giveUp)
                throw new TimeoutException($"Could not acquire entity lock '{key}' within {wait}.");

            ct.ThrowIfCancellationRequested();
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private sealed class Handle : IEntityLockHandle
    {
        private readonly IDatabase _db;
        private readonly RedisKey _key;
        private readonly RedisValue _token;
        public Handle(IDatabase db, RedisKey key, RedisValue token) => (_db, _key, _token) = (db, key, token);

        public async ValueTask DisposeAsync() =>
            await _db.ScriptEvaluateAsync(ReleaseScript, new[] { _key }, new[] { _token }).ConfigureAwait(false);
    }
}
