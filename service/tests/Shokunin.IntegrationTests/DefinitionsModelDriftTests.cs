using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The model-drift gate on the catalog's own context — the one this slice's correctness
/// actually rests on. The composite (Id, Version) key is the concurrency arbiter, and a key or index
/// that drifts out of the migration is exactly the kind of change EF emits no SQL for.</summary>
public class DefinitionsModelDriftTests
{
    [Fact]
    public void DefinitionsDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<DefinitionsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
                })
            .Options;

        using var db = new DefinitionsDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
