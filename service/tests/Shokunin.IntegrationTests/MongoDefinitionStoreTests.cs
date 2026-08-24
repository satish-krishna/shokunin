using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared DefinitionStoreContractTests suite against MongoDefinitionStore on a real
/// ephemeral mongod. Each NewStore() gets a uniquely-named database; NewStoreOnSameData() returns a
/// second store over that same database, which is what makes the concurrent-publish fact concurrent.
/// The schema initializer runs on every NewStore() because the unique index IS the arbiter — without
/// it the concurrency fact would pass by accident on an unconstrained collection.</summary>
public class MongoDefinitionStoreTests : DefinitionStoreContractTests, IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _mongo;
    private IMongoDatabase? _current;

    public MongoDefinitionStoreTests(TriageMongoFixture mongo) => _mongo = mongo;

    protected override IDefinitionStore NewStore()
    {
        var client = new MongoClient(_mongo.ConnectionString);
        _current = client.GetDatabase($"shokunin_definitions_{Guid.NewGuid():N}");
        new MongoDefinitionsSchemaInitializer(_current).Initialize(CancellationToken.None)
            .GetAwaiter().GetResult();
        return new MongoDefinitionStore(_current);
    }

    protected override IDefinitionStore NewStoreOnSameData()
    {
        if (_current is null)
        {
            throw new InvalidOperationException("NewStore must be called before NewStoreOnSameData.");
        }

        return new MongoDefinitionStore(new MongoClient(_mongo.ConnectionString)
            .GetDatabase(_current.DatabaseNamespace.DatabaseName));
    }
}
