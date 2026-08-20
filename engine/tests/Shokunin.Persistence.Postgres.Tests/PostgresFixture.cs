using System;
using System.Threading.Tasks;
using Testcontainers.PostgreSql;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Stands up a real <c>postgres:16-alpine</c> container (via Testcontainers) for the lifetime of
/// the test class that consumes it through <see cref="IClassFixture{TFixture}"/>. Mirrors
/// <c>SkeletonAppFactory</c>'s ephemeral-backend lifecycle for Mongo, but for Postgres.
/// </summary>
/// <remarks>
/// This fixture is deliberately self-contained and exposes only <see cref="ConnectionString"/> --
/// no coupling to any one test's workflow/step types. Task 2's entity-store tests and later
/// service-level tests reuse it as-is via a fresh <see cref="IClassFixture{TFixture}"/>.
/// </remarks>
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
