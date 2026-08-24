using System.Threading;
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
