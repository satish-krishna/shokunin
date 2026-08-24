using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// Ensures the catalog's indexes. Mongo has no tables to create — collections appear on first write —
/// so index creation is the whole of "make the store ready" here (ADR-0029).
/// </summary>
/// <remarks>
/// The unique (definitionId, version) index is not a query optimization, it is the concurrency
/// arbiter: two publishes that both compute the same next version cannot both land, and the loser gets
/// error 11000 and recomputes. Declared explicitly rather than leaning on _id's implicit uniqueness,
/// so the constraint the design depends on is greppable rather than emergent.
///
/// No distributed lock, deliberately: createIndexes is idempotent and serialized server-side.
/// </remarks>
public sealed class MongoDefinitionsSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<DefinitionDocument>("definitions").Indexes.CreateOneAsync(
            new CreateIndexModel<DefinitionDocument>(
                Builders<DefinitionDocument>.IndexKeys
                    .Ascending(d => d.DefinitionId)
                    .Ascending(d => d.Version),
                new CreateIndexOptions { Name = "ux_definitions_id_version", Unique = true }),
            cancellationToken: ct);
}
