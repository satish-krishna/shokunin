using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Ensures the statechart runtime's Mongo indexes. Closes a parity gap: the EF model has always
/// declared an index for the transition-log read path and Mongo has never had one (ADR-0029). Also
/// creates the <c>entities</c> collection's uniqueness arbiter now that <see cref="EntityDocument"/>
/// no longer relies on <c>_id</c> for it.
/// </summary>
/// <remarks>
/// The transition-log index is keyed on (entityId, seq), matching MongoEntityStore's actual read —
/// Filter.Eq(r => r.EntityId) with SortBy(r => r.Seq) -- the same pair the EF model indexes, now that
/// both providers order the log by the domain-owned Seq. An index on a field that does not exist is
/// not an error in Mongo, just an index nothing uses, so it is keyed through the typed builder
/// against TransitionDocument (ADR-0029) so the driver resolves the stored element names from that
/// type's explicit [BsonElement] attributes rather than from hand-written strings. The entities
/// index is a unique index on entityId; see the code comment above its creation for why it is
/// load-bearing rather than an optimization.
/// </remarks>
public sealed class MongoStatechartSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public async Task Initialize(CancellationToken ct)
    {
        await database.GetCollection<TransitionDocument>("transition_log").Indexes.CreateOneAsync(
            new CreateIndexModel<TransitionDocument>(
                Builders<TransitionDocument>.IndexKeys.Ascending(r => r.EntityId).Ascending(r => r.Seq),
                new CreateIndexOptions { Name = "ix_transition_log_entity_seq" }),
            cancellationToken: ct);

        // Load-bearing, not an optimization. EntityDocument no longer stores the entity id in _id, so
        // this index IS the uniqueness arbiter that MongoEntityStore.Create's DuplicateKey catch fires
        // on. Without it a duplicate create silently succeeds on Mongo while Postgres returns 409 --
        // a divergence in behavior, not merely in error mapping. EntityStoreContractTests'
        // Create_rejects_a_duplicate_id is the fact that proves it, and it was mutation-checked.
        await database.GetCollection<EntityDocument>("entities").Indexes.CreateOneAsync(
            new CreateIndexModel<EntityDocument>(
                Builders<EntityDocument>.IndexKeys.Ascending(e => e.EntityId),
                new CreateIndexOptions { Name = "ux_entities_entity_id", Unique = true }),
            cancellationToken: ct);

        // The (createdAt, entityId) pair matching the EF model's ix_entities_created_utc_id. Descending
        // on createdAt because newest-first is the default order; the entityId tiebreak is ascending on
        // both providers so a composite keyset cursor walks them identically.
        await database.GetCollection<EntityDocument>("entities").Indexes.CreateOneAsync(
            new CreateIndexModel<EntityDocument>(
                Builders<EntityDocument>.IndexKeys.Descending(e => e.CreatedUtc).Ascending(e => e.EntityId),
                new CreateIndexOptions { Name = "ix_entities_created_at_entity_id" }),
            cancellationToken: ct);

        // Compound index matching EF's ix_entities_parent_rollup: accelerates direct-child queries
        // and covers SummarizeChildren's $match + $group aggregation without fetching entity payloads.
        await database.GetCollection<EntityDocument>("entities").Indexes.CreateOneAsync(
            new CreateIndexModel<EntityDocument>(
                Builders<EntityDocument>.IndexKeys
                    .Ascending(e => e.ParentId)
                    .Ascending(e => e.EntityType)
                    .Ascending(e => e.State)
                    .Ascending(e => e.Status),
                new CreateIndexOptions { Name = "ix_entities_parent_rollup" }),
            cancellationToken: ct);
    }
}
