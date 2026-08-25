using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

public sealed record SubmitCommandCommand(string? CommandId, string EntityId, string? EventType, JObject? Payload);

/// <summary>
/// HTTP command intake: record the submission durably, dispatch it inline, and resolve the row to a
/// terminal status. The commands table is a receipt, not a queue -- there is no background worker,
/// because StatechartDispatcher.Dispatch already runs the transition to completion under the
/// per-entity lock and only the activity it launches is asynchronous.
/// </summary>
/// <remarks>
/// Every expected failure is a modeled Error, never an exception reaching transport, matching
/// EntityCreator. Recovery of a Pending row is client-driven and guarded by the entity's Seq: see
/// Resume below for why a moved entity resolves to Error rather than re-dispatching.
/// </remarks>
public sealed class CommandSubmitter(
    ICommandStore commands,
    IEntityStore entities,
    IStatechartDispatcher dispatcher,
    ICurrentUser currentUser,
    Func<DateTimeOffset> clock)
{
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
                : existing.Status == CommandStatus.Pending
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

        return await DispatchAndResolve(record, command.Payload, ct);
    }

    /// <summary>
    /// Recovery of a row left Pending -- by a crash, a cancelled connection, or, far more commonly, an
    /// exception out of Dispatch (a lock-acquisition timeout under contention).
    /// </summary>
    /// <remarks>
    /// If the entity's Seq still matches what was recorded before dispatch, nothing committed, so
    /// nothing can be double-applied and a re-dispatch is safe. If it has advanced, the outcome is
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

        return await DispatchAndResolve(pending, command.Payload, ct);
    }

    private async Task<Result<CommandRecord>> DispatchAndResolve(
        CommandRecord record, JObject? payload, CancellationToken ct)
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
            // The row stays Pending and the caller still gets its 202. A lock-acquisition timeout under
            // contention lands here, and the client's retry with the same command id finds the entity
            // unmoved and re-dispatches. Not rethrown: the submission IS recorded, which is exactly
            // what 202 claims, and a 500 would tell the caller nothing was accepted when something was.
            return record;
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
    private static CommandStatus StatusFor(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.Transitioned => CommandStatus.Applied,
        DispatchOutcome.Failed => CommandStatus.Applied,
        DispatchOutcome.DroppedUnhandled => CommandStatus.DroppedUnhandled,
        DispatchOutcome.DroppedStale => CommandStatus.DroppedStale,
        _ => CommandStatus.Error,
    };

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
