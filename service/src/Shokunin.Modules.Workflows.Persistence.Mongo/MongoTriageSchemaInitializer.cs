using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>
/// Ensures this module's Mongo indexes. Mongo has no tables to create — collections appear on first
/// write — so index creation is the whole of "make the store ready" here (ADR-0029).
/// </summary>
/// <remarks>
/// No distributed lock, deliberately: createIndexes is idempotent and serialized server-side, so
/// concurrent pods are safe by construction. Wrapping this in a lease would add a failure mode to
/// solve a problem it does not have. The one case needing care is changing an EXISTING index's
/// options: recreating an index with the same name and different options throws IndexOptionsConflict
/// rather than updating in place.
/// </remarks>
public sealed class MongoTriageSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<TriageDecisionDocument>("triage_decisions").Indexes.CreateOneAsync(
            new CreateIndexModel<TriageDecisionDocument>(
                Builders<TriageDecisionDocument>.IndexKeys.Ascending(d => d.CreatedUtc),
                new CreateIndexOptions { Name = "ix_triage_decisions_createdUtc" }),
            cancellationToken: ct);
}
