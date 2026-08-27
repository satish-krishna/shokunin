using System.Threading;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Runs the shared EntityQueryContractTests behavior suite against EfEntityQuery on a real Postgres
/// container. The store and the query share ONE DbContext deliberately: the suite seeds through the
/// store and reads through the query, and two contexts over the same database would let a seeded row
/// be invisible to the reader for reasons that have nothing to do with the behavior under test.
/// </summary>
public class PostgresEntityQueryTests : EntityQueryContractTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg;
    public PostgresEntityQueryTests(PostgresFixture pg) => _pg = pg;

    protected override (IEntityStore Store, IEntityQuery Query) NewPair()
    {
        var db = TestDb.NewStatechartDbContext(_pg.ConnectionString);
        new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return (new EfEntityStore(db, new NpgsqlUniqueViolationClassifier()), new EfEntityQuery(db));
    }
}
