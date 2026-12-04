using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Mongo;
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
            PayloadJson = record.PayloadJson,
            Actor = record.Actor,
        };

        try
        {
            await _collection.InsertOneAsync(document, cancellationToken: ct);
            return Unit.Value;
        }
        catch (Exception ex) when (MongoDuplicateKeyClassifier.IsDuplicateKey(ex))
        {
            return Error.Conflict($"command {record.CommandId} already exists");
        }
    }

    private static readonly string PendingName = CommandStatus.Pending.ToString();
    private static readonly string InFlightName = CommandStatus.InFlight.ToString();
    private static readonly string DeferredName = CommandStatus.Deferred.ToString();

    public async Task<Result<bool>> TryClaim(
        string commandId, DateTime claimedUtc, DateTime reclaimStaleClaimsBefore, CancellationToken ct)
    {
        // A single conditional UpdateOne, not load-then-save: the filter and the write are evaluated
        // atomically by the server, so two concurrent claims of the same row can never both match.
        var filter = Builders<CommandDocument>.Filter.And(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId),
            Builders<CommandDocument>.Filter.Or(
                Builders<CommandDocument>.Filter.Eq(d => d.Status, PendingName),
                Builders<CommandDocument>.Filter.Eq(d => d.Status, DeferredName),
                Builders<CommandDocument>.Filter.And(
                    Builders<CommandDocument>.Filter.Eq(d => d.Status, InFlightName),
                    Builders<CommandDocument>.Filter.Lt(d => d.ClaimedUtc, reclaimStaleClaimsBefore))));

        var result = await _collection.UpdateOneAsync(
            filter,
            Builders<CommandDocument>.Update.Set(d => d.Status, InFlightName).Set(d => d.ClaimedUtc, claimedUtc),
            cancellationToken: ct);

        if (result.MatchedCount > 0) return true;

        var exists = await ExistsById(commandId, ct);
        return exists ? false : Error.NotFound($"command {commandId} not found");
    }

    public async Task<Result<Unit>> Defer(string commandId, CancellationToken ct)
    {
        var filter = Builders<CommandDocument>.Filter.And(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId),
            Builders<CommandDocument>.Filter.Or(
                Builders<CommandDocument>.Filter.Eq(d => d.Status, PendingName),
                Builders<CommandDocument>.Filter.Eq(d => d.Status, InFlightName),
                Builders<CommandDocument>.Filter.Eq(d => d.Status, DeferredName)));

        var result = await _collection.UpdateOneAsync(
            filter,
            Builders<CommandDocument>.Update
                .Set(d => d.Status, DeferredName)
                .Set(d => d.ClaimedUtc, null),
            cancellationToken: ct);

        if (result.MatchedCount > 0) return Unit.Value;

        var exists = await ExistsById(commandId, ct);
        return exists ? Unit.Value : Error.NotFound($"command {commandId} not found");
    }

    public async Task<IReadOnlyList<CommandRecord>> ListDeferred(string entityId, CancellationToken ct)
    {
        var filter = Builders<CommandDocument>.Filter.And(
            Builders<CommandDocument>.Filter.Eq(d => d.Status, DeferredName),
            Builders<CommandDocument>.Filter.Eq(d => d.EntityId, entityId));

        var docs = await _collection
            .Find(filter)
            .Sort(Builders<CommandDocument>.Sort.Ascending(d => d.CreatedUtc).Ascending(d => d.Id))
            .ToListAsync(ct);

        return docs
            .Select(ToRecord)
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.CommandId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<IReadOnlyList<CommandRecord>> ListAllDeferred(CancellationToken ct)
    {
        var filter = Builders<CommandDocument>.Filter.Eq(d => d.Status, DeferredName);

        var docs = await _collection
            .Find(filter)
            .Sort(Builders<CommandDocument>.Sort.Ascending(d => d.CreatedUtc).Ascending(d => d.Id))
            .ToListAsync(ct);

        return docs
            .Select(ToRecord)
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.CommandId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct)
    {
        // Scoped to the non-terminal statuses: once a row has resolved, a later call here is a
        // no-op rather than a contradicting overwrite (see ICommandStore.Resolve's remarks).
        var filter = Builders<CommandDocument>.Filter.And(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId),
            Builders<CommandDocument>.Filter.Or(
                Builders<CommandDocument>.Filter.Eq(d => d.Status, PendingName),
                Builders<CommandDocument>.Filter.Eq(d => d.Status, InFlightName),
                Builders<CommandDocument>.Filter.Eq(d => d.Status, DeferredName)));

        var result = await _collection.UpdateOneAsync(
            filter,
            Builders<CommandDocument>.Update
                .Set(d => d.Status, status.ToString())
                .Set(d => d.Detail, detail)
                .Set(d => d.ResolvedUtc, resolvedUtc),
            cancellationToken: ct);

        if (result.MatchedCount > 0) return Unit.Value;

        var exists = await ExistsById(commandId, ct);
        return exists ? Unit.Value : Error.NotFound($"command {commandId} not found");
    }

    private async Task<bool> ExistsById(string commandId, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            Builders<CommandDocument>.Filter.Eq(d => d.Id, commandId), cancellationToken: ct);
        return await cursor.AnyAsync(ct);
    }

    private static CommandRecord ToRecord(CommandDocument d) => new(
        d.Id,
        d.EntityId,
        d.EventType,
        d.Fingerprint,
        d.PreDispatchSeq,
        Enum.Parse<CommandStatus>(d.Status),
        d.Detail,
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null,
        d.PayloadJson,
        d.Actor);
}
