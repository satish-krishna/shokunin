using System;
using System.Threading.Tasks;
using Testcontainers.PostgreSql;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Stands up a real <c>postgres:16-alpine</c> container (via Testcontainers) for the lifetime of
/// the test class that consumes it through <see cref="IClassFixture{TFixture}"/>. Copied from
/// <c>Shokunin.Persistence.Postgres.Tests.PostgresFixture</c> (that type is not public across
/// projects) -- same shape, same lifecycle.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ConnectionString
    {
        get
        {
            if (_container is null)
                throw new InvalidOperationException("PostgresFixture has not been initialized. Call InitializeAsync first.");
            return _container.GetConnectionString();
        }
    }

    public async Task InitializeAsync()
    {
        _container = new PostgreSqlBuilder().Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
