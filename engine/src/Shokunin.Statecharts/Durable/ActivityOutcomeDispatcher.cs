using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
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
/// epoch gate, not a double-advance. Shared by BOTH the fast path (this task's subscriber) and the
/// backstop sweep (Task 6) -- neither owns its own copy of this logic.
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

    /// <summary>
    /// Reads <paramref name="instanceId"/>'s terminal <c>Data</c> (an activity's own
    /// <c>{ event, payload }</c> outcome shape, per its <c>emit-outcome</c>-style leaf step) and
    /// dispatches that event to <paramref name="entityId"/>, armed on <paramref name="launchEpoch"/>.
    /// </summary>
    public async Task DispatchCompletion(string instanceId, string entityId, long launchEpoch)
    {
        // Settle-poll: the WorkflowCompleted notification precedes the terminal commit (spike §2),
        // so never trust the first read. (When called from the sweep the instance is already Complete,
        // so this returns immediately.)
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

        var data = inst.Data as JObject ?? JObject.FromObject(inst.Data);
        var evt = data["event"]?.Value<string>();
        if (evt is null)
        {
            _logger.LogWarning("Activity {Id} completed with no 'event' in terminal Data.", instanceId);
            return;
        }

        // ARMED with the launch epoch -> the epoch gate makes a duplicate (sweep vs live, or two pods) idempotent.
        await _dispatcher.Dispatch(entityId,
            new StateEvent(evt, data["payload"] as JObject, ArmedSeq: launchEpoch)).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatches the reserved <see cref="ActivityConventions.FailedEvent"/> for <paramref name="entityId"/>,
    /// armed on <paramref name="launchEpoch"/> -- Task 4's minimal <c>Failed</c> path marks the entity
    /// <see cref="Runtime.EntityStatus.Failed"/> when the current state has no domain transition for it.
    /// </summary>
    public Task DispatchFailure(string entityId, long launchEpoch) =>
        _dispatcher.Dispatch(entityId, new StateEvent(ActivityConventions.FailedEvent, ArmedSeq: launchEpoch));
}
