using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Definitions.Persistence.Sqlite;

/// <summary>
/// Lets "dotnet ef migrations add" construct <see cref="SqliteDefinitionsDbContext"/> outside a host.
/// </summary>
public sealed class SqliteDefinitionsDesignTimeFactory : IDesignTimeDbContextFactory<SqliteDefinitionsDbContext>
{
    public SqliteDefinitionsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteDefinitionsDbContext>()
            .UseSqlite(
                "Data Source=shokunin_definitions_design_time.db",
                sqlite =>
                {
                    sqlite.MigrationsAssembly(SqliteDefinitionsSchema.MigrationsAssembly);
                    sqlite.MigrationsHistoryTable(SqliteDefinitionsSchema.HistoryTable);
                })
            .Options);
}
