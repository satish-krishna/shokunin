using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>
/// The Postgres half of the commands table, behaviorally identical to MongoCommandStore and proven so
/// by the shared CommandStoreContractTests suite.
/// </summary>
/// <remarks>Public rather than internal: the contract-test subclass lives in a separate test assembly
/// and constructs this type directly against a fixture-provided context, without going through DI --
/// the same reason PgDefinitionStore is public.</remarks>
public sealed class PgCommandStore(CommandsDbContext db) : ICommandStore
{
    private static readonly NpgsqlUniqueViolationClassifier Violations = new();
    private static readonly string PendingName = CommandStatus.Pending.ToString();
    private static readonly string InFlightName = CommandStatus.InFlight.ToString();
    private static readonly string DeferredName = CommandStatus.Deferred.ToString();

    public async Task<CommandRecord?> Read(string commandId, CancellationToken ct)
    {
        var row = await db.Commands.AsNoTracking().FirstOrDefaultAsync(r => r.CommandId == commandId, ct);
        return row is null ? null : ToRecord(row);
    }

    public async Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct)
    {
        var row = new CommandRow
        {
            CommandId = record.CommandId,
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

        db.Commands.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);

            db.Entry(row).State = EntityState.Detached;
            return Unit.Value;
        }
        catch (Exception ex) when (Violations.IsUniqueViolation(ex))
        {
            db.Entry(row).State = EntityState.Detached;
            return Error.Conflict($"command {record.CommandId} already exists");
        }
    }

    public async Task<Result<bool>> TryClaim(
        string commandId, DateTime claimedUtc, DateTime reclaimStaleClaimsBefore, CancellationToken ct)
    {
        // A single conditional UPDATE, not load-then-save: ExecuteUpdateAsync issues one statement that
        // Postgres evaluates atomically, so two concurrent claims of the same row can never both match.
        var affected = await db.Commands
            .Where(r => r.CommandId == commandId
                && (r.Status == PendingName
                    || r.Status == DeferredName
                    || (r.Status == InFlightName && r.ClaimedUtc < reclaimStaleClaimsBefore)))
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, InFlightName).SetProperty(r => r.ClaimedUtc, claimedUtc),
                ct);

        if (affected > 0) return true;

        var exists = await db.Commands.AsNoTracking().AnyAsync(r => r.CommandId == commandId, ct);
        return exists ? false : Error.NotFound($"command {commandId} not found");
    }

    public async Task<Result<Unit>> Defer(string commandId, CancellationToken ct)
    {
        var affected = await db.Commands
            .Where(r => r.CommandId == commandId
                && (r.Status == PendingName || r.Status == InFlightName || r.Status == DeferredName))
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, DeferredName).SetProperty(r => r.ClaimedUtc, (DateTime?)null),
                ct);

        if (affected > 0) return Unit.Value;

        var exists = await db.Commands.AsNoTracking().AnyAsync(r => r.CommandId == commandId, ct);
        return exists ? Unit.Value : Error.NotFound($"command {commandId} not found");
    }

    public async Task<IReadOnlyList<CommandRecord>> ListDeferred(string entityId, CancellationToken ct)
    {
        var rows = await db.Commands
            .AsNoTracking()
            .Where(r => r.Status == DeferredName && r.EntityId == entityId)
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.CommandId)
            .ToListAsync(ct);

        return rows
            .Select(ToRecord)
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.CommandId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<IReadOnlyList<CommandRecord>> ListAllDeferred(CancellationToken ct)
    {
        var rows = await db.Commands
            .AsNoTracking()
            .Where(r => r.Status == DeferredName)
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.CommandId)
            .ToListAsync(ct);

        return rows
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
        var affected = await db.Commands
            .Where(r => r.CommandId == commandId
                && (r.Status == PendingName || r.Status == InFlightName || r.Status == DeferredName))
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, status.ToString())
                    .SetProperty(r => r.Detail, detail)
                    .SetProperty(r => r.ResolvedUtc, resolvedUtc),
                ct);

        if (affected > 0) return Unit.Value;

        var exists = await db.Commands.AsNoTracking().AnyAsync(r => r.CommandId == commandId, ct);
        return exists ? Unit.Value : Error.NotFound($"command {commandId} not found");
    }

    private static CommandRecord ToRecord(CommandRow r) => new(
        r.CommandId,
        r.EntityId,
        r.EventType,
        r.Fingerprint,
        r.PreDispatchSeq,
        Enum.Parse<CommandStatus>(r.Status),
        r.Detail,
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null,
        r.PayloadJson,
        r.Actor);
}
