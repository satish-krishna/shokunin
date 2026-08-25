using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// The stamping path is exercised by this test and nothing else: every other fixture in the repo
/// starts from an empty database, where migrations simply run. If this test is weakened, nothing
/// will notice that upgrading a pre-migrations database is broken (ADR-0029).
/// </summary>
public class EfSchemaInitializerTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public EfSchemaInitializerTests(PostgresFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Initialize_creates_schema_on_an_empty_database()
    {
        await using var db = NewContext(NewDatabase());

        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);

        (await db.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
        db.Entities.Any().Should().BeFalse();
    }

    [Fact]
    public async Task Initialize_stamps_and_migrates_a_database_created_by_EnsureCreated()
    {
        var connectionString = NewDatabase();

        // Reproduce the pre-slice world exactly: schema created by EnsureCreated, so the tables are
        // real and no history table exists. Pointing MigrateAsync at this without stamping fails
        // with "relation already exists".
        //
        // EnsureCreatedAsync against the LIVE context would build today's full current model,
        // including every column added by every migration after the baseline (e.g.
        // AddEntityDefinitionPin) -- indistinguishable from an up-to-date database and unable to
        // exercise the stamp-then-migrate path this test exists for. Instead, generate and run the
        // SQL for exactly the first migration, which is what a database created by EnsureCreated
        // before migrations existed actually looked like.
        await using (var legacy = NewContext(connectionString))
        {
            var migrator = legacy.GetService<IMigrator>();
            var baseline = legacy.Database.GetMigrations().First();
            var script = migrator.GenerateScript(fromMigration: Migration.InitialDatabase, toMigration: baseline);
            await legacy.Database.ExecuteSqlRawAsync(script);

            // Inserted via raw SQL, not legacy.Entities.Add/SaveChangesAsync: the EF model maps
            // DefinitionId/DefinitionVersion, which the InitialCreate-only schema above does not have
            // yet, so a change-tracked insert would reference columns that do not exist on this
            // legacy table.
            await legacy.Database.ExecuteSqlRawAsync(
                "INSERT INTO entities (\"Id\", \"EntityType\", \"State\", \"Status\", \"Data\", \"Seq\") " +
                "VALUES ('pre-existing', 't', 's', 0, '{{}}', 1)");
        }

        await using var db = NewContext(connectionString);
        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);

        (await db.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        db.Entities.Single().Id.Should().Be("pre-existing");
    }

    [Fact]
    public async Task Initialize_is_idempotent()
    {
        var connectionString = NewDatabase();
        await using var db = NewContext(connectionString);
        var initializer = new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable);

        await initializer.Initialize(CancellationToken.None);
        await initializer.Initialize(CancellationToken.None);

        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }

    private string NewDatabase()
    {
        var dbName = "s" + Guid.NewGuid().ToString("N");
        using var admin = new NpgsqlConnection(_fixture.ConnectionString);
        admin.Open();
        using var create = admin.CreateCommand();
        create.CommandText = $"CREATE DATABASE \"{dbName}\"";
        create.ExecuteNonQuery();
        return new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private static StatechartDbContext NewContext(string connectionString) =>
        new(new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
            })
            .Options);
}
