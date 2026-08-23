using System.Threading;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Runs the shared <see cref="EntityStoreContractTests"/> behavior suite against
/// <see cref="EfEntityStore"/> on a real Postgres container (ADR-0021's "one shared store contract
/// test... run against real servers"). Each <see cref="NewStore"/> call gets its own isolated
/// schema via <see cref="TestDb.NewStatechartDbContext"/> so the facts here never see another
/// test's rows.
/// </summary>
public class PostgresEntityStoreTests : EntityStoreContractTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg;
    public PostgresEntityStoreTests(PostgresFixture pg) => _pg = pg;

    protected override IEntityStore NewStore()
    {
        var db = TestDb.NewStatechartDbContext(_pg.ConnectionString);
        // NewStore is a sync override on the shared contract base -- GetAwaiter().GetResult() is
        // the async-over-sync path this repo already uses for the same reason in
        // PostgresTriageDecisionStoreTests.NewStore.
        new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return new EfEntityStore(db, new NpgsqlUniqueViolationClassifier());
    }
}
