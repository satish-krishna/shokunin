using System;
using System.Threading.Tasks;
using Testcontainers.Redis;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Stands up a real Redis container (via Testcontainers) for the lifetime of the test class that
/// consumes it through <see cref="IClassFixture{TFixture}"/>. Mirrors
/// <c>Shokunin.Statecharts.Redis.Tests.RedisFixture</c> -- same shape, same lifecycle; copied here
/// because fixtures are not public across projects (same reasoning as this project's own
/// <see cref="PostgresFixture"/>).
/// </summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private RedisContainer? _container;

    public string ConnectionString =>
        _container?.GetConnectionString()
        ?? throw new InvalidOperationException("RedisFixture has not been initialized.");

    public async Task InitializeAsync()
    {
        _container = new RedisBuilder().Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}
