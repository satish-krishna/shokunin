using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.Persistence.Sqlite.Tests;

public sealed class SqliteStatechartModelDriftTests
{
    [Fact]
    public void StatechartDbContext_model_matches_its_Sqlite_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<StatechartDbContext>()
            .UseSqlite(
                "Data Source=shokunin_model_drift.db",
                sqlite =>
                {
                    sqlite.MigrationsAssembly(SqliteStatechartSchema.MigrationsAssembly);
                    sqlite.MigrationsHistoryTable(SqliteStatechartSchema.HistoryTable);
                })
            .Options;

        using var db = new StatechartDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
