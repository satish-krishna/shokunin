using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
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
    private IMongoDatabase? _current;

    public MongoCommandStoreTests(TriageMongoFixture mongo) => _mongo = mongo;

    protected override ICommandStore NewStore()
    {
        _current = new MongoClient(_mongo.ConnectionString)
            .GetDatabase($"shokunin_commands_{Guid.NewGuid():N}");
        new MongoCommandsSchemaInitializer(_current).Initialize(CancellationToken.None)
            .GetAwaiter().GetResult();
        return new MongoCommandStore(_current);
    }

    protected override ICommandStore NewStoreOnSameData() =>
        _current is null
            ? throw new InvalidOperationException("NewStore must be called before NewStoreOnSameData.")
            : new MongoCommandStore(_current);

    /// <summary>
    /// The shared suite's Every_status_round_trips_by_name fact reads back through CommandStatus on
    /// both ends, so a store persisting the ordinal instead of the name would pass it identically.
    /// This fact reads the raw document with a BsonDocument view of the same collection and would fail
    /// if MongoCommandStore ever wrote ((int)status).ToString() instead of status.ToString(): the
    /// element would then be a BSON string holding "1", not the name -- or, had it never been
    /// .ToString()'d at all, a BSON Int32.
    /// </summary>
    [Fact]
    public async Task Status_is_persisted_as_the_enum_name_not_its_ordinal()
    {
        var store = NewStore();
        await store.Create(
            new CommandRecord(
                "cmd-1", "E1", "prd.approved", "fingerprint-a", PreDispatchSeq: 3,
                CommandStatus.Pending, Detail: null, DateTime.UtcNow, ResolvedUtc: null),
            CancellationToken.None);
        await store.Resolve("cmd-1", CommandStatus.Applied, null, DateTime.UtcNow, CancellationToken.None);

        var raw = await _current!.GetCollection<BsonDocument>("commands")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", "cmd-1"))
            .SingleAsync();

        raw["status"].BsonType.Should().Be(
            BsonType.String, "an ordinal write would store this as a number, not a string");
        raw["status"].AsString.Should().Be(nameof(CommandStatus.Applied), "an ordinal write would store \"1\" here instead of the name");
    }
}
