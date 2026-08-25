using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>The client-visible lifecycle of one submitted command. Pending is the only non-terminal
/// value; the other four are ADR-0024's dispatch verdicts made client-visible.</summary>
public enum CommandStatus
{
    Pending,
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
/// landed.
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
    DateTime? ResolvedUtc);

/// <summary>
/// The commands table, behind the same per-provider adapter shape every other cross-provider port
/// uses (ADR-0021). Proven by one shared contract suite run against real Postgres and real Mongo.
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

    /// <summary>Moves a command to a terminal status. Returns NotFound for an unknown id.</summary>
    Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct);
}
