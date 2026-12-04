using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Json;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Task 5 of the activity-spine slice A (2026-08-22): the shared logic that turns one activity
/// workflow's outcome (completed or terminated) into the next event dispatched back into the
/// statechart, epoch-armed on the launch epoch stamped by <see cref="WorkflowActivityLauncher"/>
/// (<see cref="ActivityConventions.BuildReference"/>) -- so a duplicate dispatch (the live
/// <see cref="ActivityLifecycleSubscriber"/> racing Task 6's periodic reconciliation sweep, or two
/// pods both observing the same completion) is a no-op via <see cref="StatechartDispatcher"/>'s
/// epoch gate, not a double-advance.
/// </summary>
public sealed class ActivityOutcomeDispatcher
{
    private readonly IPersistenceProvider _persistence;
    private readonly IStatechartDispatcher _dispatcher;
    private readonly ILogger<ActivityOutcomeDispatcher> _logger;

    public ActivityOutcomeDispatcher(
        IPersistenceProvider persistence, IStatechartDispatcher dispatcher, ILogger<ActivityOutcomeDispatcher> logger)
    {
        _persistence = persistence;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public async Task DispatchCompletion(string instanceId, string entityId, long launchEpoch)
    {
        var inst = await _persistence.GetWorkflowInstance(instanceId, CancellationToken.None).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (inst.Status != WorkflowStatus.Complete && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50).ConfigureAwait(false);
            inst = await _persistence.GetWorkflowInstance(instanceId, CancellationToken.None).ConfigureAwait(false);
        }

        if (inst.Status != WorkflowStatus.Complete)
        {
            _logger.LogWarning(
                "Activity instance {InstanceId} for entity {EntityId} did not settle to Complete within the poll deadline (status={Status}).",
                instanceId, entityId, inst.Status);
            return;
        }

        var data = inst.Data as JsonObject
            ?? JsonSerializer.SerializeToNode(inst.Data, ShokuninJsonOptions.Default)!.AsObject();
        var evt = data["event"]?.GetValue<string>();
        var payload = data["payload"] is JsonObject payloadObj
            ? payloadObj.DeepClone().AsObject()
            : null;

        var eventType = string.IsNullOrWhiteSpace(evt)
            ? ActivityConventions.SettledEvent
            : evt;

        await _dispatcher.Dispatch(
            entityId,
            new StateEvent(eventType, payload, ArmedSeq: launchEpoch, FromActivity: true)).ConfigureAwait(false);
    }

    public Task DispatchFailure(string entityId, long launchEpoch) =>
        _dispatcher.Dispatch(
            entityId,
            new StateEvent(ActivityConventions.FailedEvent, ArmedSeq: launchEpoch, FromActivity: true));
}
