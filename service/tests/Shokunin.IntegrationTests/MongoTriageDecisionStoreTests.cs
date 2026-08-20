using System;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Runs the shared <see cref="TriageDecisionStoreContractTests"/> behavior suite against
/// <see cref="MongoTriageDecisionStore"/> on a real ephemeral Mongo instance (ADR-0021's "one
/// shared store contract test... run against real servers"). Each <see cref="NewStore"/> call gets
/// its own, uniquely-named database on the shared <see cref="TriageMongoFixture"/> mongod, so the
/// facts here never see another test's documents.
/// </summary>
public class MongoTriageDecisionStoreTests : TriageDecisionStoreContractTests, IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _mongo;

    public MongoTriageDecisionStoreTests(TriageMongoFixture mongo) => _mongo = mongo;

    protected override ITriageDecisionStore NewStore()
    {
        var client = new MongoClient(_mongo.ConnectionString);
        var database = client.GetDatabase($"shokunin_triage_store_{Guid.NewGuid():N}");
        return new MongoTriageDecisionStore(database);
    }
}
