using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>Lets "dotnet ef migrations add" construct <see cref="TriageDbContext"/> outside a host.
/// The connection string is design-time only and is never opened during "migrations add".</summary>
public sealed class TriageDesignTimeFactory : IDesignTimeDbContextFactory<TriageDbContext>
{
    public TriageDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<TriageDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
                })
            .Options);
}
