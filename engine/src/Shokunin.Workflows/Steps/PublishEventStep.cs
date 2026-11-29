using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shokunin.Workflows.Binding;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Steps;

/// <summary>
/// A generic leaf that emits a workflow-core external event, then continues. Agent- and
/// domain-agnostic: it knows nothing of statecharts or kata. Injects <see cref="IWorkflowHost"/>
/// (DI-constructed, exactly as the kata launcher does) and awaits <c>PublishEvent</c> so a parked
/// waiter (<see cref="EventWaitStep"/>) resumes. <see cref="EventName"/> is a constant;
/// <see cref="EventKey"/> is bound literal-or-path by the loader (see
/// <c>Shokunin.Workflows.Loading.EventKeyBinding</c>); <see cref="PayloadPath"/> (optional) selects
/// the event payload out of this workflow's Data.
/// </summary>
/// <remarks>
/// <see cref="StepBodyAsync"/>, not the sync <see cref="StepBody"/>, because
/// <see cref="IWorkflowHost.PublishEvent(string, string, object, System.DateTime?)"/> returns a
/// <see cref="Task"/>; a sync body would have to block on it, which workflow-core's own executor
/// never expects a step body to do.
/// </remarks>
public sealed class PublishEventStep : StepBodyAsync
{
    private static readonly JsonPathBinder PathBinder = new();

    private readonly IWorkflowHost _host;

    public PublishEventStep(IWorkflowHost host) => _host = host;

    public string EventName { get; set; } = default!;

    public string EventKey { get; set; } = default!;

    public string? PayloadPath { get; set; }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        var data = (JsonObject)ctx.Workflow.Data;
        JsonNode? payload;
        if (string.IsNullOrEmpty(PayloadPath))
        {
            payload = new JsonObject();
        }
        else
        {
            var selection = PathBinder.Select(data, PayloadPath);
            payload = selection.Found ? selection.Value : null;
        }

        await _host.PublishEvent(EventName, EventKey, payload!).ConfigureAwait(false);

        return ExecutionResult.Next();
    }
}
