using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>Lets "dotnet ef migrations add" construct DefinitionsDbContext outside a host. The
/// connection string is design-time only and is never opened during "migrations add".</summary>
public sealed class DefinitionsDesignTimeFactory : IDesignTimeDbContextFactory<DefinitionsDbContext>
{
    public DefinitionsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<DefinitionsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
                })
            .Options);
}
