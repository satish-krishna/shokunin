using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Diagnostics;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Shared escalation timer + bridge arming helper used by <see cref="EnterStateStep"/>,
/// <see cref="ApplyTransitionStep"/> (when an activity settles in a deadline-bearing state and
/// advances <c>Seq</c>), and <see cref="DeadlineStartupRecovery"/> (when re-arming orphaned
/// deadlines after a host restart).
/// </summary>
internal static class EscalationArming
{
    /// <summary>
    /// Arms the <see cref="EscalationBridgeWorkflow"/> and <see cref="EscalationTimerWorkflow"/>
    /// pair for (<paramref name="entityId"/>, <paramref name="armedSeq"/>) with the specified
    /// <paramref name="after"/> duration string (TimeSpan or ISO-8601 duration).
    /// </summary>
    public static async Task ArmPair(
        IWorkflowHost host,
        string entityId,
        string stateName,
        long armedSeq,
        string after,
        string emitEvent,
        ILogger logger,
        bool armBridge = true,
        bool armTimer = true)
    {
        var correlationKey = EscalationTimerWorkflow.CorrelationKey(entityId, armedSeq);

        using var armSpan = StatechartDiagnostics.Source.StartActivity(StatechartDiagnostics.Spans.EscalationArm);
        armSpan?.SetTag(StatechartDiagnostics.Tags.EntityId, entityId);
        armSpan?.SetTag(StatechartDiagnostics.Tags.State, stateName);
        armSpan?.SetTag(StatechartDiagnostics.Tags.ArmedSeq, armedSeq);

        try
        {
            if (armBridge)
            {
                await host.StartWorkflow(EscalationBridgeWorkflow.Id, new JsonObject
                {
                    ["entityId"] = entityId,
                    ["correlationKey"] = correlationKey,
                }, reference: correlationKey).ConfigureAwait(false);
            }

            if (armTimer)
            {
                await host.StartWorkflow(EscalationTimerWorkflow.Id, new JsonObject
                {
                    ["after"] = after,
                    ["correlationKey"] = correlationKey,
                    ["timeoutPayload"] = new JsonObject
                    {
                        ["type"] = emitEvent,
                        ["armedSeq"] = armedSeq,
                    },
                }, reference: correlationKey).ConfigureAwait(false);
            }

            logger.LogInformation(
                "Armed escalation deadline {After} on state {State} for entity {EntityId} (armedSeq {ArmedSeq}, key {CorrelationKey}).",
                after, stateName, entityId, armedSeq, correlationKey);
        }
        catch (Exception ex)
        {
            armSpan?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Determines when <paramref name="entity"/> entered its current state by checking its most
    /// recent transition log entry, falling back to <see cref="EntityInstance.CreatedUtc"/> when
    /// the entity has no transitions (e.g. initial state or seeded row).
    /// </summary>
    public static DateTimeOffset ResolveEnteredAt(EntityInstance entity, IEntityStore store)
    {
        var log = store.Log(entity.Id);
        if (log.Count > 0)
        {
            return log[^1].At;
        }

        return new DateTimeOffset(DateTime.SpecifyKind(entity.CreatedUtc, DateTimeKind.Utc));
    }

    public static string FormatRemaining(TimeSpan remaining) =>
        (remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining)
            .ToString("c", CultureInfo.InvariantCulture);
}
