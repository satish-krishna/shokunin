using System.Threading;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Runs the shared <see cref="TriageDecisionStoreContractTests"/> behavior suite against
/// <see cref="PgTriageDecisionStore"/> on a real Postgres container (ADR-0021's "one shared store
/// contract test... run against real servers"). Each <see cref="NewStore"/> call gets a fresh,
/// empty <c>triage_decisions</c> table (via <c>TRUNCATE</c>) on the class-shared container so the
/// facts here never see another test's rows.
/// </summary>
public class PostgresTriageDecisionStoreTests : TriageDecisionStoreContractTests, IClassFixture<TriagePostgresFixture>
{
    private readonly TriagePostgresFixture _pg;

    public PostgresTriageDecisionStoreTests(TriagePostgresFixture pg) => _pg = pg;

    protected override ITriageDecisionStore NewStore()
    {
        var options = new DbContextOptionsBuilder<TriageDbContext>()
            .UseNpgsql(_pg.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
            })
            .Options;
        var db = new TriageDbContext(options);
        new EfSchemaInitializer<TriageDbContext>(db, TriageSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        db.Database.ExecuteSqlRaw("TRUNCATE TABLE triage_decisions");
        return new PgTriageDecisionStore(db);
    }
}
