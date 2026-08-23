using System;
using Npgsql;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Mints a fresh, uniquely named Postgres DATABASE against the shared <see cref="PostgresFixture"/>
/// container and returns a connection string pointed at it, so every test in this project (Tasks
/// 5-10) gets a genuinely isolated database -- both for workflow-core's own tables (created via
/// <c>AddPostgresPersistence</c>'s <c>canCreateDB</c>/<c>canMigrateDB</c>) and for
/// <c>StatechartDbContext</c>'s <c>entities</c>/<c>transition_log</c> tables (built by the caller
/// running its migrations via <c>EfSchemaInitializer</c>, resolved from the DI container
/// <c>AddPostgresPersistence</c> configures -- see
/// <c>Shokunin.Persistence.Postgres.Tests.TestDb</c>'s remarks on why database-level isolation is
/// still needed even though schema no longer comes from <c>EnsureCreated()</c>).
/// </summary>
internal static class TestDb
{
    public static string NewIsolatedConnectionString(string connectionString)
    {
        var dbName = "sd" + Guid.NewGuid().ToString("N");

        using (var admin = new NpgsqlConnection(connectionString))
        {
            admin.Open();
            using var create = admin.CreateCommand();
            create.CommandText = $"CREATE DATABASE \"{dbName}\"";
            create.ExecuteNonQuery();
        }

        return new NpgsqlConnectionStringBuilder(connectionString) { Database = dbName }.ConnectionString;
    }
}
