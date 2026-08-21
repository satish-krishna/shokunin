using System;
using System.Threading.Tasks;
using Testcontainers.PostgreSql;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Stands up a real <c>postgres:16-alpine</c> container (via Testcontainers) for the lifetime of
/// the test class that consumes it through <see cref="IClassFixture{TFixture}"/>. Deliberate
/// duplicate of <c>Shokunin.Persistence.Postgres.Tests.PostgresFixture</c> (engine test project,
/// a different assembly this service test project does not reference) -- per the persistence-
/// provider-rework Task 5 fixture ruling, a little duplication here is fine, and Task 8 reuses this
/// copy for <c>SkeletonAppFactory</c>.
/// </summary>
public sealed class TriagePostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ConnectionString
    {
        get
        {
            if (_container is null)
                throw new InvalidOperationException("TriagePostgresFixture has not been initialized. Call InitializeAsync first.");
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
