using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Entities.Persistence.Sqlite;

/// <summary>
/// Lets "dotnet ef migrations add" construct <see cref="SqliteCommandsDbContext"/> outside a host.
/// </summary>
public sealed class SqliteCommandsDesignTimeFactory : IDesignTimeDbContextFactory<SqliteCommandsDbContext>
{
    public SqliteCommandsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteCommandsDbContext>()
            .UseSqlite(
                "Data Source=shokunin_commands_design_time.db",
                sqlite =>
                {
                    sqlite.MigrationsAssembly(SqliteCommandsSchema.MigrationsAssembly);
                    sqlite.MigrationsHistoryTable(SqliteCommandsSchema.HistoryTable);
                })
            .Options);
}
