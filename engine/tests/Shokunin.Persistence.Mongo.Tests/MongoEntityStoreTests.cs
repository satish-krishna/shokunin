using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Mongo.Tests;

/// <summary>
/// Runs the shared <see cref="EntityStoreContractTests"/> behavior suite against
/// <see cref="MongoEntityStore"/> on a real ephemeral Mongo instance (ADR-0021's "one shared store
/// contract test... run against real servers"). Each <see cref="NewStore"/> call gets its own,
/// uniquely-named database on the shared <see cref="MongoFixture"/> mongod, so the facts here never
/// see another test's documents.
/// </summary>
public class MongoEntityStoreTests : EntityStoreContractTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _mongo;

    public MongoEntityStoreTests(MongoFixture mongo) => _mongo = mongo;

    protected override IEntityStore NewStore()
    {
        var client = new MongoClient(_mongo.ConnectionString);
        var database = client.GetDatabase($"shokunin_entity_store_{Guid.NewGuid():N}");
        new MongoStatechartSchemaInitializer(database).Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return new MongoEntityStore(database);
    }
}
