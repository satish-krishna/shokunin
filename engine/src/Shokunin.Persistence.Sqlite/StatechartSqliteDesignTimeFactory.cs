using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Sqlite;

/// <summary>
/// Lets "dotnet ef migrations add" construct <see cref="StatechartDbContext"/> for SQLite outside a
/// host. The connection string is design-time only.
/// </summary>
public sealed class StatechartSqliteDesignTimeFactory : IDesignTimeDbContextFactory<StatechartDbContext>
{
    public StatechartDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<StatechartDbContext>()
            .UseSqlite(
                "Data Source=shokunin_design_time.db",
                sqlite =>
                {
                    sqlite.MigrationsAssembly(SqliteStatechartSchema.MigrationsAssembly);
                    sqlite.MigrationsHistoryTable(SqliteStatechartSchema.HistoryTable);
                })
            .Options);
}

/// <summary>Migration coordinates every SQLite statechart call site must agree on.</summary>
public static class SqliteStatechartSchema
{
    public const string HistoryTable = "__ef_history_statecharts";
    public const string MigrationsAssembly = "Shokunin.Persistence.Sqlite";
}
