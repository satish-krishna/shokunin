using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Locking;
using StackExchange.Redis;

namespace Shokunin.Statecharts.Redis;

public static class RedisLockRegistration
{
    /// <summary>
    /// Registers the Redis-backed <see cref="IEntityLock"/> at the composition root (never
    /// auto-discovered — ADR-0021 philosophy). The multiplexer is a singleton (StackExchange.Redis is
    /// built to be shared); the lock is stateless over it.
    /// </summary>
    public static IServiceCollection AddRedisEntityLock(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(connectionString));
        services.AddSingleton<IEntityLock, RedisEntityLock>();
        return services;
    }
}
