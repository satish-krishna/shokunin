using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Ensures the statechart runtime's Mongo indexes. Closes a parity gap: the EF model has always
/// declared an index for the transition-log read path and Mongo has never had one (ADR-0029).
/// </summary>
/// <remarks>
/// Keyed on (EntityId, Seq), matching MongoEntityStore's actual read — Filter.Eq(r => r.EntityId)
/// with SortBy(r => r.Seq). NOT (EntityId, RowId): RowId is a store-owned EF column with no Mongo
/// counterpart, and an index on a field that does not exist is not an error, just an index nothing
/// uses. Element names are PascalCase because TransitionRecord is mapped directly by the driver.
/// </remarks>
public sealed class MongoStatechartSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<TransitionRecord>("transition_log").Indexes.CreateOneAsync(
            new CreateIndexModel<TransitionRecord>(
                Builders<TransitionRecord>.IndexKeys.Ascending(r => r.EntityId).Ascending(r => r.Seq),
                new CreateIndexOptions { Name = "ix_transition_log_entity_seq" }),
            cancellationToken: ct);
}
