using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Persistence.Mongo;

/// <summary>
/// The Mongo half of the commands table, behaviorally identical to PgCommandStore and proven so by the
/// shared CommandStoreContractTests suite.
/// </summary>
/// <remarks>Public rather than internal: the contract-test subclass constructs this type directly from
/// a separate test assembly, without going through DI.</remarks>
public sealed class MongoCommandStore : ICommandStore
{
    private const int DuplicateKey = 11000;

    private readonly IMongoCollection<CommandDocument> _collection;

    public MongoCommandStore(IMongoDatabase database) =>
        _collection = database.GetCollection<CommandDocument>("commands");

    public async Task<CommandRecord?> Read(string commandId, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId), cancellationToken: ct);
        var document = await cursor.FirstOrDefaultAsync(ct);

        return document is null ? null : ToRecord(document);
    }

    public async Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct)
    {
        var document = new CommandDocument
        {
            Id = record.CommandId,
            EntityId = record.EntityId,
            EventType = record.EventType,
            Fingerprint = record.Fingerprint,
            PreDispatchSeq = record.PreDispatchSeq,
            Status = record.Status.ToString(),
            Detail = record.Detail,
            CreatedUtc = record.CreatedUtc,
            ResolvedUtc = record.ResolvedUtc,
        };

        try
        {
            await _collection.InsertOneAsync(document, cancellationToken: ct);
            return Unit.Value;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            return Error.Conflict($"command {record.CommandId} already exists");
        }
    }

    public async Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct)
    {
        var result = await _collection.UpdateOneAsync(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId),
            Builders<CommandDocument>.Update
                .Set(d => d.Status, status.ToString())
                .Set(d => d.Detail, detail)
                .Set(d => d.ResolvedUtc, resolvedUtc),
            cancellationToken: ct);

        // MatchedCount, not ModifiedCount: resolving to the status a row already carries modifies
        // nothing and must still succeed, or a retried resolve turns into a spurious NotFound.
        return result.MatchedCount == 0
            ? Error.NotFound($"command {commandId} not found")
            : Unit.Value;
    }

    /// <summary>A duplicate-key rejection is server error 11000, surfaced as MongoWriteException on a
    /// single insert and MongoBulkWriteException when batched. Both are matched, for the reason
    /// MongoDuplicateKeyClassifier states: a store that only handles the single-insert shape silently
    /// stops classifying the moment a caller batches.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex switch
    {
        MongoWriteException write => write.WriteError?.Code == DuplicateKey,
        MongoBulkWriteException bulk => bulk.WriteErrors.Any(e => e.Code == DuplicateKey),
        _ => false,
    };

    private static CommandRecord ToRecord(CommandDocument d) => new(
        d.Id,
        d.EntityId,
        d.EventType,
        d.Fingerprint,
        d.PreDispatchSeq,
        Enum.Parse<CommandStatus>(d.Status),
        d.Detail,
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null);
}
