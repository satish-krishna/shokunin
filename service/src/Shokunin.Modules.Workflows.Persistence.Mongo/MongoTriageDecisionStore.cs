using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Domain;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>Translates between the <see cref="TriageDecision"/> domain type and the stored
/// <see cref="TriageDecisionDocument"/> shape in a "triage_decisions" collection on the shared
/// <see cref="IMongoDatabase"/> the Mongo adapter (<c>Shokunin.Persistence.Mongo.
/// MongoPersistenceRegistration.AddMongoPersistence</c>) owns (ADR-0021's "one store for all data")
/// -- this store never opens its own <see cref="IMongoClient"/>/connection. Like
/// <c>PgTriageDecisionStore</c> with <c>TriageDecisionRow</c>, the domain class is no longer the
/// persistence schema.</summary>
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
    private readonly IMongoCollection<TriageDecisionDocument> _collection;

    public MongoTriageDecisionStore(IMongoDatabase database)
    {
        _collection = database.GetCollection<TriageDecisionDocument>("triage_decisions");
    }

    public Task Save(TriageDecision record, CancellationToken ct) =>
        _collection.InsertOneAsync(
            new TriageDecisionDocument
            {
                Id = record.Id,
                Severity = record.Severity,
                RecommendedAction = record.RecommendedAction,
                Decision = record.Decision,
                CreatedUtc = record.CreatedUtc,
            },
            cancellationToken: ct);

    // Explicit sort by CreatedUtc: the store owns ordering, not Mongo's incidental return order.
    // Both Mongo and Postgres providers sort identically, so TriageDecisionStoreContractTests
    // ordering fact is satisfied consistently.
    public async Task<IReadOnlyList<TriageDecision>> All(CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            FilterDefinition<TriageDecisionDocument>.Empty,
            new FindOptions<TriageDecisionDocument>
            {
                Sort = Builders<TriageDecisionDocument>.Sort.Ascending(d => d.CreatedUtc),
            },
            ct);

        var documents = await cursor.ToListAsync(ct);
        return documents.Select(d => new TriageDecision
        {
            Id = d.Id,
            Severity = d.Severity,
            RecommendedAction = d.RecommendedAction,
            Decision = d.Decision,
            CreatedUtc = d.CreatedUtc,
        }).ToList();
    }
}
