using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Persistence.Sqlite;
using Shokunin.Modules.Entities.Persistence.Sqlite;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Model-drift gates for the SQLite module contexts (Definitions and Commands).</summary>
public sealed class SqliteModelDriftTests
{
    [Fact]
    public void SqliteDefinitionsDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<SqliteDefinitionsDbContext>()
            .UseSqlite(
                "Data Source=shokunin_definitions_drift.db",
                sqlite =>
                {
                    sqlite.MigrationsAssembly(SqliteDefinitionsSchema.MigrationsAssembly);
                    sqlite.MigrationsHistoryTable(SqliteDefinitionsSchema.HistoryTable);
                })
            .Options;

        using var db = new SqliteDefinitionsDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }

    [Fact]
    public void SqliteCommandsDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<SqliteCommandsDbContext>()
            .UseSqlite(
                "Data Source=shokunin_commands_drift.db",
                sqlite =>
                {
                    sqlite.MigrationsAssembly(SqliteCommandsSchema.MigrationsAssembly);
                    sqlite.MigrationsHistoryTable(SqliteCommandsSchema.HistoryTable);
                })
            .Options;

        using var db = new SqliteCommandsDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
