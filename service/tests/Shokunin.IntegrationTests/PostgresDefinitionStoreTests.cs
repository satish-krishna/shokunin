using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared DefinitionStoreContractTests suite against PgDefinitionStore on a real
/// Postgres container. Each NewStore() truncates the table on the class-shared container, so the facts
/// never see another fact's rows; NewStoreOnSameData() returns a second context over that same
/// truncated table, which is what makes the concurrent-publish fact genuinely concurrent.</summary>
public class PostgresDefinitionStoreTests : DefinitionStoreContractTests, IClassFixture<TriagePostgresFixture>
{
    private readonly TriagePostgresFixture _pg;

    public PostgresDefinitionStoreTests(TriagePostgresFixture pg) => _pg = pg;

    protected override IDefinitionStore NewStore()
    {
        var db = NewContext();
        db.Database.ExecuteSqlRaw("TRUNCATE TABLE definitions");
        return new PgDefinitionStore(db);
    }

    protected override IDefinitionStore NewStoreOnSameData() => new PgDefinitionStore(NewContext());

    /// <summary>
    /// The shared suite's concurrent-publish fact only proves {1, 2} shows up -- it cannot tell a
    /// genuine collision (one insert rejected, the loser retries) apart from two publishes that never
    /// overlapped at all. This fact forces the collision deterministically and checks both halves
    /// PgDefinitionStore's retry loop depends on: that the composite key rejects the duplicate row,
    /// and that NpgsqlUniqueViolationClassifier recognizes that rejection for what it is.
    /// </summary>
    [Fact]
    public async Task A_duplicate_id_and_version_is_rejected_by_the_store_and_classified_as_a_uniqueness_violation()
    {
        var store = NewStore();
        await store.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, "{}", "user:pm"), CancellationToken.None);

        using var db = NewContext();
        db.Definitions.Add(new DefinitionRow
        {
            Id = "ticket",
            Version = 1,
            Kind = DefinitionKind.Statechart.ToString(),
            Text = "{}",
            ContentHash = DefinitionContentHash.Of("{}"),
            Status = DefinitionStatus.Active.ToString(),
            CreatedUtc = DateTime.UtcNow,
            CreatedBy = "user:pm",
        });

        var thrown = await Record.ExceptionAsync(() => db.SaveChangesAsync(CancellationToken.None));

        thrown.Should().NotBeNull("a second row with the same (Id, Version) violates the composite primary key");
        new NpgsqlUniqueViolationClassifier().IsUniqueViolation(thrown!).Should()
            .BeTrue("this is the exact exception shape PgDefinitionStore.Publish's catch filter depends on");
    }

    private DefinitionsDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<DefinitionsDbContext>()
            .UseNpgsql(_pg.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
            })
            .Options;
        var db = new DefinitionsDbContext(options);
        new EfSchemaInitializer<DefinitionsDbContext>(db, DefinitionsSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
