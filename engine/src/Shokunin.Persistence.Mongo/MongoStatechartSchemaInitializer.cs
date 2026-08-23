using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Ensures the statechart runtime's Mongo indexes. Closes a parity gap: the EF model has always
/// declared an index for the transition-log read path and Mongo has never had one (ADR-0029).
/// </summary>
/// <remarks>
/// Keyed on (entityId, seq), matching MongoEntityStore's actual read — Filter.Eq(r => r.EntityId)
/// with SortBy(r => r.Seq) -- the same pair the EF model indexes, now that both providers order the
/// log by the domain-owned Seq. An index on a field that does not exist is not an error in Mongo,
/// just an index nothing uses, so it is keyed through the typed builder against TransitionDocument (ADR-0029) so the driver
/// resolves the stored element names from that type's explicit [BsonElement] attributes rather than
/// from hand-written strings.
/// </remarks>
public sealed class MongoStatechartSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<TransitionDocument>("transition_log").Indexes.CreateOneAsync(
            new CreateIndexModel<TransitionDocument>(
                Builders<TransitionDocument>.IndexKeys.Ascending(r => r.EntityId).Ascending(r => r.Seq),
                new CreateIndexOptions { Name = "ix_transition_log_entity_seq" }),
            cancellationToken: ct);
}
