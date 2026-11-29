using System.Threading.Tasks;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// The test double for <see cref="IActivityLauncher"/> (per the task brief): rather than exposing an
/// internal call counter for tests to inspect, it "launches" an activity by publishing a scripted
/// outcome event through the SAME durable <see cref="IWorkflowHost"/> the rest of the harness uses --
/// <c>"activity.launched"</c>, keyed by the entity id, carrying the launched <c>activityId</c> as
/// payload. Tests observe the launch the same way they observe any other durable side effect: by
/// parking a small <c>waitFor</c> workflow on that event and polling it to <c>Complete</c> (see
/// <c>DurableTransitionTests</c>'s <c>ActivityLaunchObserverJson</c>), matching this repo's
/// "assert observable behavior, not internal counters" rule.
/// </summary>
/// <remarks>
/// DI-constructed (needs <see cref="IWorkflowHost"/> injected, exactly like
/// <see cref="Shokunin.Workflows.Steps.PublishEventStep"/> does) -- registered as the
/// <see cref="IActivityLauncher"/> implementation in the test harness's host, resolved lazily so
/// there is no ordering issue with <see cref="IWorkflowHost"/>'s own registration.
/// </remarks>
public sealed class ScriptedActivityLauncher : IActivityLauncher
{
    public const string EventName = "activity.launched";

    private readonly IWorkflowHost _host;

    public ScriptedActivityLauncher(IWorkflowHost host) => _host = host;

    public async Task Launch(string activityId, EntityInstance entity)
    {
        var payload = new JsonObject { ["activityId"] = activityId };
        await _host.PublishEvent(EventName, entity.Id, payload).ConfigureAwait(false);
    }
}
