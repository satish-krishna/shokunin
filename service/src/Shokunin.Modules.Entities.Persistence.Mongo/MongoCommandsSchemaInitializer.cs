using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// Ensures the commands collection's indexes. Mongo has no tables to create -- collections appear on
/// first write -- so index creation is the whole of "make the store ready" here (ADR-0029).
/// </summary>
/// <remarks>
/// Unlike the definitions collection, the uniqueness this design depends on is _id's own: the command
/// id IS the document key, so a duplicate insert is rejected without any declared index. This index is
/// on entityId, matching ix_commands_entity_id on the Postgres side, so both providers answer "what
/// was sent to this entity" the same way rather than one of them scanning.
///
/// No distributed lock, deliberately: createIndexes is idempotent and serialized server-side.
/// </remarks>
public sealed class MongoCommandsSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<CommandDocument>("commands").Indexes.CreateManyAsync(
            [
                new CreateIndexModel<CommandDocument>(
                    Builders<CommandDocument>.IndexKeys.Ascending(d => d.EntityId),
                    new CreateIndexOptions { Name = "ix_commands_entity_id" }),
                new CreateIndexModel<CommandDocument>(
                    Builders<CommandDocument>.IndexKeys.Ascending(d => d.Status).Ascending(d => d.EntityId),
                    new CreateIndexOptions { Name = "ix_commands_status_entity_id" }),
            ],
            cancellationToken: ct);
}
