using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

public sealed record SubmitCommandCommand(string? CommandId, string EntityId, string? EventType, JsonObject? Payload);

/// <summary>
/// HTTP command intake: record the submission durably, dispatch it inline, and resolve the row to a
/// terminal status. The commands table is a receipt, not a queue -- there is no background worker,
/// because StatechartDispatcher.Dispatch already runs the transition to completion under the
/// per-entity lock and only the activity it launches is asynchronous.
/// </summary>
/// <remarks>
/// Every expected failure is a modeled Error, never an exception reaching transport, matching
/// EntityCreator. Recovery of a Pending or InFlight row is client-driven and guarded by two mechanisms
/// together, not the Seq check alone: see Resume for why a moved entity resolves to Error rather than
/// re-dispatching, and ClaimAndDispatch for the atomic claim that actually fences a concurrent retry
/// against an in-flight dispatch -- the Seq check by itself is read outside the entity lock and cannot
/// do that alone.
/// </remarks>
public sealed class CommandSubmitter(
    ICommandStore commands,
    IEntityStore entities,
    IStatechartDispatcher dispatcher,
    ICurrentUser currentUser,
    Func<DateTimeOffset> clock)
{
    /// <summary>
    /// How long an InFlight claim is trusted before a later caller may treat it as abandoned by a
    /// crashed process and reclaim it. Set comfortably above the engine's hardcoded worst case for one
    /// Dispatch call (30s lock wait + 30s sync run = 60s, both hardcoded in the engine today -- see
    /// ADR-0033's open edges), so a live, still-running dispatch is never reclaimed out from under it.
    /// </summary>
    private static readonly TimeSpan StaleClaimThreshold = TimeSpan.FromSeconds(90);

    public async Task<Result<CommandRecord>> Submit(SubmitCommandCommand command, CancellationToken ct)
    {
        var commandId = CommandId.Validate(command.CommandId);
        if (!commandId.IsSuccess) return commandId.Error!;

        var entityId = EntityId.Validate(command.EntityId);
        if (!entityId.IsSuccess) return entityId.Error!;

        if (string.IsNullOrWhiteSpace(command.EventType))
            return Error.Validation("An event type is required.");

        // A caller able to post activity.succeeded could complete an activity that never ran; one able
        // to post activity.failed could forge the terminal failure mark ApplyTransitionStep writes.
        // The activity spine keeps its in-process door, which is the only caller with any business
        // using these types.
        if (command.EventType.StartsWith(ActivityConventions.ReservedEventPrefix, StringComparison.Ordinal))
            return Error.Validation(
                $"Event types starting with '{ActivityConventions.ReservedEventPrefix}' are reserved for the activity runtime.");

        var fingerprint = CommandFingerprint.Of(entityId.Value!, command.EventType, command.Payload);

        var existing = await commands.Read(commandId.Value!, ct);
        if (existing is not null)
        {
            return existing.Fingerprint != fingerprint
                ? Error.Conflict(
                    $"Command '{commandId.Value}' was already submitted with different content. "
                    + "An idempotency key may not be reused for different work.")
                : existing.Status is CommandStatus.Pending or CommandStatus.InFlight
                    ? await Resume(existing, command, ct)
                    : existing;   // a true replay of a settled command: return the stored outcome
        }

        // The entity must exist before anything durable is written: a command against a nonexistent
        // entity is a bad request, not a receipt worth keeping.
        var entity = entities.Load(entityId.Value!);
        if (entity is null)
            return Error.NotFound($"Entity '{entityId.Value}' was not found.");

        var record = new CommandRecord(
            commandId.Value!, entityId.Value!, command.EventType, fingerprint,
            entity.Seq, CommandStatus.Pending, Detail: null, clock().UtcDateTime, ResolvedUtc: null);

        var created = await commands.Create(record, ct);
        if (!created.IsSuccess)
        {
            // Lost a race with another first-use of this id. The winner's row is the truth, so re-read
            // and take the replay path rather than reporting a conflict the caller cannot act on.
            var winner = await commands.Read(commandId.Value!, ct);
            if (winner is null)
                return Error.Unexpected(
                    "command_vanished_after_conflict",
                    $"Command '{commandId.Value}' was rejected as a duplicate but could not be read back.");

            return winner.Fingerprint == fingerprint
                ? winner
                : Error.Conflict(
                    $"Command '{commandId.Value}' was already submitted with different content.");
        }

        return await ClaimAndDispatch(record, command.Payload, ct);
    }

    /// <summary>
    /// Recovery of a row left Pending or InFlight -- by a crash, a cancelled connection, or, far more
    /// commonly, an exception out of Dispatch (a lock-acquisition timeout under contention).
    /// </summary>
    /// <remarks>
    /// If the entity's Seq still matches what was recorded before dispatch, nothing committed, so
    /// nothing can be double-applied and a re-dispatch is safe -- gated by ClaimAndDispatch's atomic
    /// claim, not by this Seq check alone: the Seq check happens outside the entity lock and is a
    /// TOCTOU against a concurrent in-flight dispatch on its own, which is exactly the race Critical
    /// Finding 1 named. The claim is what actually makes it safe. If Seq has advanced, the outcome is
    /// genuinely unknowable: the earlier dispatch may have committed and then failed to update the
    /// row. Re-applying would risk double-firing a state event, so the row is resolved to Error with
    /// an explicit message instead. This can under-report -- an unrelated concurrent event moves the
    /// entity while ours never ran -- and that is the deliberate trade: under-reporting is recoverable
    /// by a caller, double-firing is not.
    /// </remarks>
    private async Task<Result<CommandRecord>> Resume(
        CommandRecord pending, SubmitCommandCommand command, CancellationToken ct)
    {
        var entity = entities.Load(pending.EntityId);
        if (entity is null)
            return Error.NotFound($"Entity '{pending.EntityId}' was not found.");

        if (entity.Seq != pending.PreDispatchSeq)
        {
            return await Resolve(
                pending,
                CommandStatus.Error,
                $"The outcome of this command is indeterminate: entity '{pending.EntityId}' advanced from "
                + $"seq {pending.PreDispatchSeq} to {entity.Seq} while the command was pending, so it was "
                + "not re-applied.",
                ct);
        }

        return await ClaimAndDispatch(pending, command.Payload, ct);
    }

    /// <summary>
    /// Claims exclusive ownership of dispatching this command before touching the engine at all. This
    /// is the fix for Critical Finding 1: the Seq guard above is read outside the entity lock, so on
    /// its own it is a check against an in-flight dispatch, not a fence against one. TryClaim's single
    /// atomic conditional write is the fence -- only the caller that wins it may dispatch; the loser
    /// returns the winner's row rather than dispatching a second time.
    /// </summary>
    private async Task<Result<CommandRecord>> ClaimAndDispatch(
        CommandRecord record, JsonObject? payload, CancellationToken ct)
    {
        var now = clock().UtcDateTime;
        var claimed = await commands.TryClaim(record.CommandId, now, now - StaleClaimThreshold, ct);
        if (!claimed.IsSuccess) return claimed.Error!;

        if (!claimed.Value)
        {
            // Lost the claim: another caller already owns this dispatch, or has already resolved it.
            // Report the store's current truth rather than dispatch a second time.
            var current = await commands.Read(record.CommandId, ct);
            return current is null
                ? Error.Unexpected(
                    "command_vanished_after_claim_lost",
                    $"Command '{record.CommandId}' could not be claimed and could not be read back.")
                : current;
        }

        return await DispatchAndResolve(record, payload, ct);
    }

    private async Task<Result<CommandRecord>> DispatchAndResolve(
        CommandRecord record, JsonObject? payload, CancellationToken ct)
    {
        DispatchOutcome outcome;
        try
        {
            outcome = await dispatcher.Dispatch(
                record.EntityId,
                new StateEvent(record.EventType, payload, currentUser.Actor));
        }
        catch (Exception)
        {
            // The row stays InFlight (this call already won its claim) and the caller still gets its
            // 202 -- InFlight maps to the same "pending" wire value as Pending, so this is invisible to
            // the client. A lock-acquisition timeout under contention lands here, and a retry within
            // StaleClaimThreshold finds the claim still live and reports the current stored state
            // without re-dispatching; a retry after the threshold reclaims the row and re-dispatches.
            // Not rethrown: the submission IS recorded, which is exactly what 202 claims, and a 500
            // would tell the caller nothing was accepted when something was.
            return record with { Status = CommandStatus.InFlight };
        }

        return await Resolve(record, StatusFor(outcome), DetailFor(outcome), ct);
    }

    private async Task<Result<CommandRecord>> Resolve(
        CommandRecord record, CommandStatus status, string? detail, CancellationToken ct)
    {
        var resolvedUtc = clock().UtcDateTime;
        var resolved = await commands.Resolve(record.CommandId, status, detail, resolvedUtc, ct);
        if (!resolved.IsSuccess) return resolved.Error!;

        return record with { Status = status, Detail = detail, ResolvedUtc = resolvedUtc };
    }

    /// <summary>
    /// The dispatch verdict as a client-visible status. Failed maps to Applied because the
    /// activity-failed mark DID write a seq-fenced entity change and a transition record; it is not a
    /// separate client-facing status, and adding one would expand a frozen vocabulary. A client cannot
    /// reach it anyway, since the reserved-prefix guard rejects the event types that produce it.
    /// </summary>
    /// <remarks>
    /// Exhaustive over every DispatchOutcome member, with no default arm. DispatchOutcome is the
    /// ENGINE's vocabulary -- a different assembly, a different author -- so a wildcard here would let
    /// a sixth member silently acquire CommandStatus.Error with no build break, the same failure mode
    /// ADR-0033 removed from CommandResponse.WireStatus by dropping ITS default arm. The compiler flags
    /// an unmapped member (CS8509) the moment DispatchOutcome grows one.
    /// <para>
    /// CS8524 is suppressed narrowly here, mirroring WireStatus's suppression and for the same reason:
    /// it is a different diagnostic from CS8509 and this does not touch CS8509, which stays live.
    /// DispatchOutcome only ever originates from the engine's own code, never from a cast or
    /// Enum.Parse over caller-supplied data, so no out-of-range value can reach this method.
    /// </para>
    /// </remarks>
#pragma warning disable CS8524 // see the remarks above: no out-of-range DispatchOutcome can reach here
    private static CommandStatus StatusFor(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.Transitioned => CommandStatus.Applied,
        DispatchOutcome.Failed => CommandStatus.Applied,
        DispatchOutcome.DroppedUnhandled => CommandStatus.DroppedUnhandled,
        DispatchOutcome.DroppedStale => CommandStatus.DroppedStale,
        DispatchOutcome.Error => CommandStatus.Error,
    };
#pragma warning restore CS8524

    private static string? DetailFor(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.DroppedUnhandled =>
            "No transition matched this event in the entity's current state; the entity was not advanced.",
        DispatchOutcome.DroppedStale =>
            "The entity had already moved past the point this event was armed against.",
        DispatchOutcome.Error =>
            "The transition failed and the entity was not advanced by this event.",
        _ => null,
    };
}
