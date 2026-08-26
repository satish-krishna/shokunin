using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Mongo.Tests;

/// <summary>
/// Runs the shared EntityQueryContractTests behavior suite against MongoEntityQuery on a real
/// ephemeral Mongo instance. Each NewPair call gets its own uniquely-named database on the shared
/// mongod, so facts never see another test's documents.
/// </summary>
public class MongoEntityQueryTests : EntityQueryContractTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _mongo;

    public MongoEntityQueryTests(MongoFixture mongo) => _mongo = mongo;

    protected override (IEntityStore Store, IEntityQuery Query) NewPair()
    {
        var client = new MongoClient(_mongo.ConnectionString);
        var database = client.GetDatabase($"shokunin_entity_query_{Guid.NewGuid():N}");
        new MongoStatechartSchemaInitializer(database).Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return (new MongoEntityStore(database), new MongoEntityQuery(database));
    }
}
