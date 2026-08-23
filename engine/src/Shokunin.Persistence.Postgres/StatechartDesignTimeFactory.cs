using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Lets "dotnet ef migrations add" construct <see cref="StatechartDbContext"/> outside a host. The
/// connection string is design-time only: EF needs a provider configured to generate provider-
/// specific SQL, and never opens this connection during "migrations add".
/// </summary>
public sealed class StatechartDesignTimeFactory : IDesignTimeDbContextFactory<StatechartDbContext>
{
    public StatechartDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
                })
            .Options);
}

/// <summary>The migration coordinates every call site must agree on: the registration, the design-time
/// factory, and every test fixture. A fixture that disagrees migrates into a different history table
/// and re-runs migrations that were already applied.</summary>
public static class StatechartSchema
{
    public const string HistoryTable = "__ef_history_statecharts";
    public const string MigrationsAssembly = "Shokunin.Persistence.Postgres";

    /// <summary>A table the pre-migrations EnsureCreated schema always created. Its presence is how
    /// EfSchemaInitializer recognizes a database that predates migrations.</summary>
    public const string ProbeTable = "entities";
}
