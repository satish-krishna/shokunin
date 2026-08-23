using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Persistence.Mongo;
using Shokunin.Persistence.Mongo;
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

    /// <summary>
    /// The engine-side initializer is covered here, on the same fixture, because nothing else
    /// executes it: no host calls <c>AddMongoPersistence</c> and the Mongo contract tests
    /// construct <c>MongoEntityStore</c> directly, so without this fact the transition-log index
    /// is created in neither production nor any test (ADR-0029).
    /// </summary>
    [Fact]
    public async Task Statechart_initialize_creates_the_transition_log_index()
    {
        var database = NewDatabase();

        await new MongoStatechartSchemaInitializer(database).Initialize(CancellationToken.None);

        var indexes = await ListIndexNames(database, "transition_log");
        indexes.Should().Contain("ix_transition_log_entity_seq");
    }

    [Fact]
    public async Task Statechart_initialize_is_idempotent()
    {
        var database = NewDatabase();
        var initializer = new MongoStatechartSchemaInitializer(database);

        await initializer.Initialize(CancellationToken.None);
        await initializer.Initialize(CancellationToken.None);

        var indexes = await ListIndexNames(database, "transition_log");
        indexes.Count(n => n == "ix_transition_log_entity_seq").Should().Be(1);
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
