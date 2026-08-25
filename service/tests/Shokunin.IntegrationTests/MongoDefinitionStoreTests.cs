using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared DefinitionStoreContractTests suite against MongoDefinitionStore on a real
/// ephemeral mongod. Each NewStore() gets a uniquely-named database; NewStoreOnSameData() returns a
/// further store over that same database, which is what makes the concurrency fact concurrent.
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
        return new MongoDefinitionStore(_current, Races.For<MongoDefinitionStore>());
    }

    protected override IDefinitionStore NewStoreOnSameData()
    {
        if (_current is null)
        {
            throw new InvalidOperationException("NewStore must be called before NewStoreOnSameData.");
        }

        return new MongoDefinitionStore(
            new MongoClient(_mongo.ConnectionString).GetDatabase(_current.DatabaseNamespace.DatabaseName),
            Races.For<MongoDefinitionStore>());
    }

    /// <summary>
    /// The shared suite's concurrent-publish fact only proves {1, 2} shows up -- it cannot tell a
    /// genuine collision (one insert rejected, the loser retries) apart from two publishes that never
    /// overlapped at all. This fact forces the collision deterministically. The inserted document
    /// deliberately carries a DIFFERENT _id than the published one: reusing the same _id would be
    /// rejected by _id's own implicit uniqueness and would prove nothing about the explicit
    /// (definitionId, version) index this design actually names as the arbiter.
    /// </summary>
    [Fact]
    public async Task A_duplicate_id_and_version_is_rejected_by_the_store_and_classified_as_a_uniqueness_violation()
    {
        var store = NewStore();
        await store.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, "{}", "user:pm"), CancellationToken.None);

        var collection = _current!.GetCollection<DefinitionDocument>("definitions");
        var duplicate = new DefinitionDocument
        {
            Id = "a-different-id-entirely",
            DefinitionId = "ticket",
            Version = 1,
            Kind = DefinitionKind.Statechart.ToString(),
            Text = "{}",
            ContentHash = DefinitionContentHash.Of("{}"),
            Status = DefinitionStatus.Active.ToString(),
            CreatedUtc = DateTime.UtcNow,
            CreatedBy = "user:pm",
        };

        var thrown = await Record.ExceptionAsync(() => collection.InsertOneAsync(duplicate, cancellationToken: CancellationToken.None));

        thrown.Should().NotBeNull("a second document with the same (definitionId, version) violates ux_definitions_id_version");
        MongoDuplicateKeyClassifier.IsDuplicateKey(thrown!).Should()
            .BeTrue("this is the exact exception shape MongoDefinitionStore.Publish's catch filter depends on");
    }
}
