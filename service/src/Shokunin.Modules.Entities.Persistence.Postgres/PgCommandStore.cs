using System;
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
        };

        db.Commands.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);

            // Detached after a successful write too, not only on the violation path below: without
            // this, the row stays tracked in this context's identity map, so a second Create for the
            // same CommandId on the same context throws InvalidOperationException out of EF's identity
            // map -- before Postgres is ever consulted -- instead of reaching SaveChangesAsync and
            // producing the modeled Conflict. Detaching makes this store stateless per call, which is
            // also the right shape for a Scoped store reused across a request.
            db.Entry(row).State = EntityState.Detached;
            return Unit.Value;
        }
        catch (Exception ex) when (Violations.IsUniqueViolation(ex))
        {
            // Detached before returning: EF's identity map would otherwise hand back this rejected row
            // on the caller's next read, and the caller's very next move is to re-read and replay.
            db.Entry(row).State = EntityState.Detached;
            return Error.Conflict($"command {record.CommandId} already exists");
        }
    }

    public async Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct)
    {
        var row = await db.Commands.FirstOrDefaultAsync(r => r.CommandId == commandId, ct);
        if (row is null)
        {
            return Error.NotFound($"command {commandId} not found");
        }

        row.Status = status.ToString();
        row.Detail = detail;
        row.ResolvedUtc = resolvedUtc;
        await db.SaveChangesAsync(ct);
        return Unit.Value;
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
        r.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null);
}
