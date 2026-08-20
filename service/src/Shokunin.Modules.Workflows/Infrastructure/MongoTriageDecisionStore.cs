using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Domain;

namespace Shokunin.Modules.Workflows.Infrastructure;

/// <summary>Writes TriageDecision to a "triage_decisions" collection in the same Mongo database workflow-core
/// persists to. The driver maps the "Id" string property to _id by convention.</summary>
/// <remarks>Public rather than internal: <c>TriageDecisionStoreTests</c> (a separate test assembly, no
/// <c>InternalsVisibleTo</c> configured anywhere in this repo) constructs this type directly to
/// round-trip against an ephemeral Mongo instance without going through DI.</remarks>
public sealed class MongoTriageDecisionStore : ITriageDecisionStore
{
    private readonly IMongoCollection<TriageDecision> _collection;

    public MongoTriageDecisionStore(IMongoClient client, IOptions<WorkflowsOptions> options)
    {
        _collection = client.GetDatabase(options.Value.DatabaseName).GetCollection<TriageDecision>("triage_decisions");
    }

    public Task Save(TriageDecision record, CancellationToken ct) => _collection.InsertOneAsync(record, cancellationToken: ct);

    public async Task<IReadOnlyList<TriageDecision>> All(CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(FilterDefinition<TriageDecision>.Empty, cancellationToken: ct);
        return await cursor.ToListAsync(ct);
    }
}
