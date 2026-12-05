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
    Func<DateTimeOffset> clock,
    DeferredCommandDrainer? drainer = null)
{
    /// <summary>
    /// How long an InFlight claim is trusted before a later caller may treat it as abandoned by a
    /// crashed process and reclaim it. Set comfortably above the engine's hardcoded worst case for one
    /// Dispatch call (30s lock wait + 30s sync run = 60s, both hardcoded in the engine today -- see
    /// ADR-0033's open edges), so a live, still-running dispatch is never reclaimed out from under it.
    /// </summary>
    internal static readonly TimeSpan StaleClaimThreshold = TimeSpan.FromSeconds(90);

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
        // Similarly, child.* events are reserved for hierarchy propagation from child state changes.
        if (command.EventType.StartsWith(ActivityConventions.ReservedEventPrefix, StringComparison.Ordinal))
            return Error.Validation(
                $"Event types starting with '{ActivityConventions.ReservedEventPrefix}' are reserved for the activity runtime.");

        if (command.EventType.StartsWith(ChildConventions.ReservedEventPrefix, StringComparison.Ordinal))
            return Error.Validation(
                $"Event types starting with '{ChildConventions.ReservedEventPrefix}' are reserved for the hierarchy runtime.");

        var fingerprint = CommandFingerprint.Of(entityId.Value!, command.EventType, command.Payload);

        var existing = await commands.Read(commandId.Value!, ct);
        if (existing is not null)
        {
            if (existing.Fingerprint != fingerprint)
            {
                return Error.Conflict(
                    $"Command '{commandId.Value}' was already submitted with different content. "
                    + "An idempotency key may not be reused for different work.");
            }

            if (existing.Status == CommandStatus.Deferred)
            {
                return await ReplayDeferred(existing, ct);
            }

            return existing.Status is CommandStatus.Pending or CommandStatus.InFlight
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
            entity.Seq, CommandStatus.Pending, Detail: null, clock().UtcDateTime, ResolvedUtc: null,
            PayloadJson: command.Payload?.ToJsonString(),
            Actor: currentUser.Actor);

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

    private async Task<Result<CommandRecord>> ReplayDeferred(CommandRecord deferred, CancellationToken ct)
    {
        var entity = entities.Load(deferred.EntityId);
        if (entity is not null && entity.Status != EntityStatus.InProgress && drainer is not null)
        {
            await drainer.DrainEntityAsync(deferred.EntityId, ct);
            var updated = await commands.Read(deferred.CommandId, ct);
            if (updated is not null)
            {
                return updated;
            }
        }

        return deferred;
    }

    /// <summary>
    /// Recovery of a row left Pending or InFlight -- by a crash, a cancelled connection, or, far more
    /// commonly, an exception out of Dispatch (a lock-acquisition timeout under contention).
    /// </summary>
    private async Task<Result<CommandRecord>> Resume(
        CommandRecord pending, SubmitCommandCommand command, CancellationToken ct)
    {
        var entity = entities.Load(pending.EntityId);
        if (entity is null)
            return Error.NotFound($"Entity '{pending.EntityId}' was not found.");

        // For an InFlight row, another caller (or DeferredCommandDrainer) may currently hold a live
        // claim: never overwrite a live claim with an indeterminate Error. Attempt the atomic claim
        // first; only a row we actually reclaim (or a Pending row with no live claim) is evaluated
        // against PreDispatchSeq.
        if (pending.Status == CommandStatus.InFlight)
        {
            var now = clock().UtcDateTime;
            var claimed = await commands.TryClaim(pending.CommandId, now, now - StaleClaimThreshold, ct);
            if (!claimed.IsSuccess) return claimed.Error!;
            if (!claimed.Value)
            {
                var current = await commands.Read(pending.CommandId, ct);
                return current is null
                    ? Error.Unexpected(
                        "command_vanished_after_claim_lost",
                        $"Command '{pending.CommandId}' could not be claimed and could not be read back.")
                    : current;
            }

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

            return await DispatchAndResolve(pending, command.Payload, ct);
        }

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
        var preSeq = entities.Load(record.EntityId)?.Seq ?? record.PreDispatchSeq;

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

        if (outcome == DispatchOutcome.Deferred)
        {
            var deferred = await commands.Defer(record.CommandId, ct);
            if (!deferred.IsSuccess) return deferred.Error!;

            // Close the lost-wakeup race: if the in-flight activity already settled or moved the
            // entity between Dispatch returning Deferred and Defer committing, drain immediately so
            // the command never strands in Deferred.
            var after = entities.Load(record.EntityId);
            if (drainer is not null
                && after is not null
                && (after.Status != EntityStatus.InProgress || after.Seq != preSeq))
            {
                await drainer.DrainEntityAsync(record.EntityId, ct);
                var current = await commands.Read(record.CommandId, ct);
                if (current is not null)
                {
                    return current;
                }
            }

            return record with { Status = CommandStatus.Deferred };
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
    /// a new member silently acquire CommandStatus.Error with no build break, the same failure mode
    /// ADR-0033 removed from CommandResponse.WireStatus by dropping ITS default arm. The compiler flags
    /// an unmapped member (CS8509) the moment DispatchOutcome grows one.
    /// </remarks>
#pragma warning disable CS8524 // see the remarks above: no out-of-range DispatchOutcome can reach here
    internal static CommandStatus StatusFor(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.Transitioned => CommandStatus.Applied,
        DispatchOutcome.Failed => CommandStatus.Applied,
        DispatchOutcome.DroppedUnhandled => CommandStatus.DroppedUnhandled,
        DispatchOutcome.DroppedStale => CommandStatus.DroppedStale,
        DispatchOutcome.Error => CommandStatus.Error,
        DispatchOutcome.Deferred => CommandStatus.Deferred,
    };
#pragma warning restore CS8524

    internal static string? DetailFor(DispatchOutcome outcome) => outcome switch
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
