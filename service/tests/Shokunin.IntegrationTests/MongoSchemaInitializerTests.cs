using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

public class MongoSchemaInitializerTests : IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _fixture;

    public MongoSchemaInitializerTests(TriageMongoFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Initialize_creates_the_createdUtc_index()
    {
        var database = NewDatabase();

        await new MongoTriageSchemaInitializer(database).Initialize(CancellationToken.None);

        var indexes = await ListIndexNames(database, "triage_decisions");
        indexes.Should().Contain("ix_triage_decisions_createdUtc");
    }

    [Fact]
    public async Task Initialize_is_idempotent()
    {
        var database = NewDatabase();
        var initializer = new MongoTriageSchemaInitializer(database);

        await initializer.Initialize(CancellationToken.None);
        await initializer.Initialize(CancellationToken.None);

        var indexes = await ListIndexNames(database, "triage_decisions");
        indexes.Count(n => n == "ix_triage_decisions_createdUtc").Should().Be(1);
    }

    private IMongoDatabase NewDatabase() =>
        new MongoClient(_fixture.ConnectionString).GetDatabase("s" + System.Guid.NewGuid().ToString("N"));

    private static async Task<System.Collections.Generic.List<string>> ListIndexNames(
        IMongoDatabase database, string collection)
    {
        var cursor = await database.GetCollection<BsonDocument>(collection).Indexes.ListAsync();
        var all = await cursor.ToListAsync();
        return all.Select(d => d["name"].AsString).ToList();
    }
}
