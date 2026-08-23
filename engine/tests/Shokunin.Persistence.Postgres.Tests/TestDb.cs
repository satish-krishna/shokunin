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
/// A fresh database per call still matters even though schema is now built by migrations, not
/// <c>EnsureCreated()</c>: it is what gives concurrent/repeated contract-test store instances their
/// own tables to race and mutate, independent of any other call's rows.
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
            .UseNpgsql(isolatedConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
            })
            .Options;
        return new StatechartDbContext(options);
    }
}
