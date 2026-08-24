using System;
using System.Collections.Generic;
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
/// never see another fact's rows; NewStoreOnSameData() returns a further context over that same
/// truncated table, which is what makes the concurrency fact genuinely concurrent.</summary>
/// <remarks>Every context this class opens is owned by the class and disposed with it. xUnit builds a
/// new instance per fact, so that is the tightest lifetime available: the contexts a fact opened —
/// several per round of the concurrency fact — close when that fact ends, rather than being left to a
/// finalizer that never runs while the container is still up.</remarks>
public class PostgresDefinitionStoreTests : DefinitionStoreContractTests, IClassFixture<TriagePostgresFixture>, IDisposable
{
    private readonly TriagePostgresFixture _pg;
    private readonly List<DefinitionsDbContext> _contexts = new();

    public PostgresDefinitionStoreTests(TriagePostgresFixture pg) => _pg = pg;

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }

        _contexts.Clear();
        GC.SuppressFinalize(this);
    }

    protected override IDefinitionStore NewStore()
    {
        var db = NewContext();
        // Concatenated rather than interpolated: ProbeTable is a const, so this folds to a literal
        // and no EF raw-SQL analyzer has an interpolation to complain about.
        db.Database.ExecuteSqlRaw("TRUNCATE TABLE " + DefinitionsSchema.ProbeTable);
        return new PgDefinitionStore(db, Races.For<PgDefinitionStore>());
    }

    protected override IDefinitionStore NewStoreOnSameData() =>
        new PgDefinitionStore(NewContext(), Races.For<PgDefinitionStore>());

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

        var db = NewContext();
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
        _contexts.Add(db);
        new EfSchemaInitializer<DefinitionsDbContext>(db, DefinitionsSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
