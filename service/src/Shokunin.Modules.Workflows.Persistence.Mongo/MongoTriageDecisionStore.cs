using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Domain;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>Writes <see cref="TriageDecision"/> to a "triage_decisions" collection on the shared
/// <see cref="IMongoDatabase"/> the Mongo adapter (<c>Shokunin.Persistence.Mongo.
/// MongoPersistenceRegistration.AddMongoPersistence</c>) owns (ADR-0021's "one store for all data")
/// -- this store never opens its own <see cref="IMongoClient"/>/connection. The driver maps the
/// "Id" string property to _id by convention.</summary>
/// <remarks>
/// <para>
/// Moved here (Task 5 of the persistence-provider-rework) from
/// <c>Shokunin.Modules.Workflows.Infrastructure.MongoTriageDecisionStore</c>, and rebound: the old
/// constructor took <c>IMongoClient</c> + <c>IOptions&lt;WorkflowsOptions&gt;</c> and opened its own
/// database handle; this one takes the shared <see cref="IMongoDatabase"/> singleton directly, the
/// same way <c>MongoEntityStore</c> does.
/// </para>
/// <para>
/// Public rather than internal: <c>TriageDecisionStoreContractTests</c>' Mongo subclass (a separate
/// test assembly, no <c>InternalsVisibleTo</c> configured anywhere in this repo) constructs this
/// type directly to round-trip against an ephemeral Mongo instance without going through DI.
/// </para>
/// </remarks>
public sealed class MongoTriageDecisionStore : ITriageDecisionStore
{
    private readonly IMongoCollection<TriageDecision> _collection;

    public MongoTriageDecisionStore(IMongoDatabase database)
    {
        _collection = database.GetCollection<TriageDecision>("triage_decisions");
    }

    public Task Save(TriageDecision record, CancellationToken ct) => _collection.InsertOneAsync(record, cancellationToken: ct);

    // Explicit CreatedUtc ordering -- the store owns "in order" (per the swapping-providers
    // findings), not Mongo's natural (unspecified) return order. PgTriageDecisionStore.All sorts
    // the same way, so both providers satisfy TriageDecisionStoreContractTests' ordering fact
    // identically.
    public async Task<IReadOnlyList<TriageDecision>> All(CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            FilterDefinition<TriageDecision>.Empty,
            new FindOptions<TriageDecision> { Sort = Builders<TriageDecision>.Sort.Ascending(d => d.CreatedUtc) },
            ct);
        return await cursor.ToListAsync(ct);
    }
}
