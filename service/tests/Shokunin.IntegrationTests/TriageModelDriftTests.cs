using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The model-drift gate on the Workflows module's own context. See EfModelDriftGate for why
/// index and constraint drift needs a gate that column drift does not.</summary>
public class TriageModelDriftTests
{
    [Fact]
    public void TriageDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<TriageDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
                })
            .Options;

        using var db = new TriageDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
