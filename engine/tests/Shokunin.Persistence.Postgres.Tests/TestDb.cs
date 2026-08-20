using System;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Builds a <see cref="StatechartDbContext"/> against a real Postgres server, scoped to a fresh,
/// uniquely-named DATABASE per call so that concurrent/repeated contract-test store instances
/// against the same <see cref="PostgresFixture"/> container never collide on table state.
/// </summary>
/// <remarks>
/// Isolating by database name -- not just schema -- matters here: <c>Database.EnsureCreated()</c>
/// only creates schema objects the first time a given physical database is seen. Once the
/// fixture's default database exists, a second <c>NewStore()</c> call that only varied the Postgres
/// schema would find "the database" already there and skip table creation entirely, leaving that
/// store pointed at tables that were never made. A brand-new database name makes every
/// <c>EnsureCreated()</c> call genuinely fresh.
/// </remarks>
internal static class TestDb
{
    public static StatechartDbContext NewStatechartDbContext(string connectionString)
    {
        var dbName = "s" + Guid.NewGuid().ToString("N");

        using (var admin = new NpgsqlConnection(connectionString))
        {
            admin.Open();
            using var create = admin.CreateCommand();
            create.CommandText = $"CREATE DATABASE \"{dbName}\"";
            create.ExecuteNonQuery();
        }

        var isolatedConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Database = dbName }.ConnectionString;
        var options = new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(isolatedConnectionString)
            .Options;
        return new StatechartDbContext(options);
    }
}
