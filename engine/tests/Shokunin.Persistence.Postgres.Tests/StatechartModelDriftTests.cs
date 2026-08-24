using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// The silent half of schema drift, made loud. EF emits SQL naming every mapped column, so a column
/// with no migration fails on the first query — but it emits nothing naming an index, unique
/// constraint, check constraint, default value, or max length, so editing OnModelCreating and
/// skipping "migrations add" leaves the suite green and the constraint absent. This fact diffs the
/// context's current model against its own migration snapshot and fails on any difference.
/// </summary>
/// <remarks>
/// No database and no container: IMigrationsModelDiffer works entirely off the design-time model and
/// the compiled snapshot, which is why this is a plain fact rather than an integration test. It is
/// the EF Core 8 equivalent of "dotnet ef migrations has-pending-model-changes", a CLI command that
/// arrived in EF Core 9 — the machinery, unlike the command, is public on 8.
/// </remarks>
public class StatechartModelDriftTests
{
    [Fact]
    public void StatechartDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
                })
            .Options;

        using var db = new StatechartDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
