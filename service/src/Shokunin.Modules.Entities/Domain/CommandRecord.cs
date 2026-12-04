using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>The client-visible lifecycle of one submitted command. Pending, InFlight, and Deferred
/// are the non-terminal values; the other four are ADR-0024's dispatch verdicts made client-visible.
/// InFlight means a caller has claimed exclusive ownership of dispatching this command (see
/// <see cref="ICommandStore.TryClaim"/>), and Deferred means the command arrived while an activity
/// was in flight and is waiting for the entity to settle before being applied or dropped. All three
/// non-terminal statuses map to the same "pending" wire value -- the wire vocabulary is frozen at
/// five values.
/// </summary>
public enum CommandStatus
{
    Pending,
    InFlight,
    Deferred,
    Applied,
    DroppedUnhandled,
    DroppedStale,
    Error,
}

/// <summary>
/// One durable command submission. <see cref="PreDispatchSeq"/> is the entity's Seq as read
/// immediately before dispatch, and is what makes recovery of a Pending row safe: if the entity has
/// not moved, nothing committed and a re-dispatch cannot double-apply; if it has, the outcome is
/// unknowable and the row resolves to Error rather than re-applying an event that may already have
/// landed. <see cref="PayloadJson"/> and <see cref="Actor"/> are stored so a <see cref="CommandStatus.Deferred"/>
/// command can be drained automatically (including across host restarts) without requiring the caller
/// to resubmit.
/// </summary>
public sealed record CommandRecord(
    string CommandId,
    string EntityId,
    string EventType,
    string Fingerprint,
    long PreDispatchSeq,
    CommandStatus Status,
    string? Detail,
    DateTime CreatedUtc,
    DateTime? ResolvedUtc,
    string? PayloadJson = null,
    string? Actor = null);

/// <summary>
/// The commands table, behind the same per-provider adapter shape every other cross-provider port
/// uses (ADR-0021). Proven by one shared contract suite run against real Postgres, Mongo, and FileSystem.
/// </summary>
/// <remarks>
/// Every expected failure is a modeled Result, never an exception -- the convention IDefinitionStore
/// established for module ports. The engine's own IEntityStore throws ConcurrencyException instead,
/// because it predates that convention and serves a different layer; do not copy it here.
/// </remarks>
public interface ICommandStore
{
    /// <summary>The stored command, or null when this id has never been submitted.</summary>
    Task<CommandRecord?> Read(string commandId, CancellationToken ct);

    /// <summary>
    /// Writes a new command. A duplicate command id returns <see cref="Error.Conflict"/> rather than
    /// overwriting: the uniqueness of the id is the arbiter when two first-uses of one id race, and
    /// the loser recovers by re-reading and taking the replay path.
    /// </summary>
    Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct);

    /// <summary>
    /// Moves a command from Pending or Deferred to InFlight, atomically, so exactly one caller owns
    /// the dispatch for a given command id. A single conditional write on every provider -- never
    /// load-then-save -- because a read-then-write here reintroduces the exact TOCTOU race this
    /// method exists to close (see ADR-0033's "Pending rows" section).
    /// </summary>
    /// <param name="commandId">The command to claim.</param>
    /// <param name="claimedUtc">The claim timestamp to record if this call wins.</param>
    /// <param name="reclaimStaleClaimsBefore">
    /// A row already InFlight is also claimable if its recorded claim timestamp is strictly before this
    /// value -- the bounded-staleness recovery for an InFlight row a crashed process abandoned before
    /// resolving it. A fresh, still-live claim (timestamp at or after this value) is left alone.
    /// </param>
    /// <returns>
    /// <c>true</c> if this call won the claim; <c>false</c> if the row exists but is not claimable right
    /// now (another caller holds a live claim, or the command has already resolved); <see
    /// cref="Error.NotFound"/> for an unknown id.
    /// </returns>
    Task<Result<bool>> TryClaim(
        string commandId, DateTime claimedUtc, DateTime reclaimStaleClaimsBefore, CancellationToken ct);

    /// <summary>
    /// Moves a non-terminal command (Pending or InFlight) to <see cref="CommandStatus.Deferred"/>
    /// and clears its claim timestamp so it can be drained automatically once the entity settles.
    /// Refuses to move a row out of a terminal status (silent no-op, matching <see cref="Resolve"/>).
    /// </summary>
    Task<Result<Unit>> Defer(string commandId, CancellationToken ct);

    /// <summary>
    /// Lists all <see cref="CommandStatus.Deferred"/> commands for <paramref name="entityId"/> in
    /// FIFO order (<see cref="CommandRecord.CreatedUtc"/> ascending, tie-broken by
    /// <see cref="CommandRecord.CommandId"/> ordinal ascending).
    /// </summary>
    Task<IReadOnlyList<CommandRecord>> ListDeferred(string entityId, CancellationToken ct);

    /// <summary>
    /// Lists all <see cref="CommandStatus.Deferred"/> commands across all entities in FIFO order,
    /// used on host startup to drain commands that were held when the previous host stopped.
    /// </summary>
    Task<IReadOnlyList<CommandRecord>> ListAllDeferred(CancellationToken ct);

    /// <summary>
    /// Moves a command to a terminal status. Returns NotFound for an unknown id. Refuses to move a row
    /// OUT of a terminal status: once a command has resolved, a later Resolve call (a late lock-timeout
    /// catch racing an earlier successful resolve, for example) is a silent no-op rather than a
    /// contradicting overwrite, and still reports success so a retried resolve of the SAME status stays
    /// idempotent.
    /// </summary>
    Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct);
}
