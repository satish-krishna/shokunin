using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared CommandStoreContractTests suite against MongoCommandStore on a real
/// ephemeral mongod. Each NewStore() gets a uniquely-named database, and the schema initializer runs
/// on every one so the collection is indexed the way a real host would have it.</summary>
public class MongoCommandStoreTests : CommandStoreContractTests, IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _mongo;

    public MongoCommandStoreTests(TriageMongoFixture mongo) => _mongo = mongo;

    protected override ICommandStore NewStore()
    {
        var database = new MongoClient(_mongo.ConnectionString)
            .GetDatabase($"shokunin_commands_{Guid.NewGuid():N}");
        new MongoCommandsSchemaInitializer(database).Initialize(CancellationToken.None)
            .GetAwaiter().GetResult();
        return new MongoCommandStore(database);
    }
}
