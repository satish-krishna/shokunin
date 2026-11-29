using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The first production <see cref="IActivityLauncher"/> (activity-spine slice A, Task 3): starts the
/// target state's activity as a REAL durable workflow-core workflow, via the exact
/// <c>IWorkflowHost.StartWorkflow(id, JsonObject, reference: key)</c> overload <c>EnterStateStep</c>
/// already uses for the escalation timer/bridge pair.
/// </summary>
public sealed class WorkflowActivityLauncher : IActivityLauncher
{
    private readonly IWorkflowHost _host;

    public WorkflowActivityLauncher(IWorkflowHost host) => _host = host;

    public async Task Launch(string activityId, EntityInstance entity)
    {
        var seed = new JsonObject
        {
            ["entityId"] = entity.Id,
            ["data"] = entity.Data.DeepClone(),
        };
        await _host.StartWorkflow(
            activityId,
            seed,
            reference: ActivityConventions.BuildReference(entity.Id, entity.Seq)).ConfigureAwait(false);
    }
}
