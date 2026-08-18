using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Switchyard.Modules.Workflows.Domain;

namespace Switchyard.Modules.Workflows.Infrastructure;

/// <summary>Writes ToyRecord to a "toy_records" collection in the same Mongo database workflow-core
/// persists to. The driver maps the "Id" string property to _id by convention.</summary>
/// <remarks>Public rather than internal: <c>ToyRecordStoreTests</c> (a separate test assembly, no
/// <c>InternalsVisibleTo</c> configured anywhere in this repo) constructs this type directly to
/// round-trip against an ephemeral Mongo instance without going through DI.</remarks>
public sealed class MongoToyRecordStore : IToyRecordStore
{
    private readonly IMongoCollection<ToyRecord> _collection;

    public MongoToyRecordStore(IMongoClient client, IOptions<WorkflowsOptions> options)
    {
        _collection = client.GetDatabase(options.Value.DatabaseName).GetCollection<ToyRecord>("toy_records");
    }

    public Task Save(ToyRecord record, CancellationToken ct) => _collection.InsertOneAsync(record, cancellationToken: ct);

    public async Task<ToyRecord?> Get(string id, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(r => r.Id == id, cancellationToken: ct);
        return await cursor.FirstOrDefaultAsync(ct);
    }
}
