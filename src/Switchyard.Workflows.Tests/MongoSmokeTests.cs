using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Proves the EphemeralMongo-backed <see cref="MongoFixture"/> stands up a reachable mongod (single-
/// node replica set) before any workflow-persistence code exists. Ported pattern from
/// <c>WorkflowBinding.Spike.Tests.MongoFixtureSmokeTests</c>.
/// </summary>
public class MongoSmokeTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public MongoSmokeTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Mongo_is_reachable()
    {
        var client = new MongoClient(_fixture.ConnectionString);
        var database = client.GetDatabase(_fixture.DatabaseName);

        var pingCommand = new BsonDocument("ping", 1);
        var result = await database.RunCommandAsync<BsonDocument>(pingCommand);

        result["ok"].ToDouble().Should().Be(1.0);
    }
}
