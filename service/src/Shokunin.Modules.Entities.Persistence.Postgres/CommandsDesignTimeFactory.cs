using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>Lets "dotnet ef migrations add" construct CommandsDbContext outside a host. The
/// connection string is design-time only and is never opened during "migrations add".</summary>
public sealed class CommandsDesignTimeFactory : IDesignTimeDbContextFactory<CommandsDbContext>
{
    public CommandsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CommandsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
                })
            .Options);
}
