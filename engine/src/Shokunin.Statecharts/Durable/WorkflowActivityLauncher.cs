using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The first production <see cref="IActivityLauncher"/> (activity-spine slice A, Task 3): starts the
/// target state's activity as a REAL durable workflow-core workflow, via the exact
/// <c>IWorkflowHost.StartWorkflow(id, JObject, reference: key)</c> overload <c>EnterStateStep</c>
/// already uses for the escalation timer/bridge pair (see <c>EnterStateStep.cs:101-105</c>). Unlike
/// the tests' <c>ScriptedActivityLauncher</c>, this does not script or observe the activity's
/// outcome itself -- the activity runs to its own completion independently, and a later
/// subscriber/sweep (Tasks 5-6) reads that outcome back and dispatches it into the statechart,
/// routing on the <see cref="ActivityConventions.BuildReference"/> reference stamped here.
/// </summary>
public sealed class WorkflowActivityLauncher : IActivityLauncher
{
    private readonly IWorkflowHost _host;

    public WorkflowActivityLauncher(IWorkflowHost host) => _host = host;

    /// <summary>Starts <paramref name="activityId"/> seeded with the entity's id and data, referenced by
    /// <see cref="ActivityConventions.BuildReference"/> keyed on <paramref name="entity"/>'s id and its
    /// current <see cref="EntityInstance.Seq"/> -- which, at this call site (<c>EnterStateStep</c>,
    /// downstream of <c>ApplyTransitionStep</c>'s write), IS the entry/launch epoch: the seq the
    /// transition just wrote when entering the state that owns this activity.</summary>
    public async Task Launch(string activityId, EntityInstance entity)
    {
        var seed = new JObject { ["entityId"] = entity.Id, ["data"] = entity.Data };
        await _host.StartWorkflow(
            activityId,
            seed,
            reference: ActivityConventions.BuildReference(entity.Id, entity.Seq)).ConfigureAwait(false);
    }
}
