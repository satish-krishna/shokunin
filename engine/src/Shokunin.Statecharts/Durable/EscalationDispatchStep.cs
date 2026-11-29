using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The ONE entity-aware step in the whole escalation-timer composition (Task 7): the second half of
/// <see cref="EscalationBridgeWorkflow"/>, downstream of its <c>EventWaitStep</c>. Reads the landed
/// publish payload -- <c>{ type, armedSeq }</c>, exactly what <see cref="EnterStateStep"/> seeded as
/// <see cref="EscalationTimerWorkflow"/>'s <c>timeoutPayload</c> -- and turns it into one
/// <see cref="IStatechartDispatcher.Dispatch"/> call carrying <c>armedSeq</c> as
/// <see cref="StateEvent.ArmedSeq"/>, so the dispatcher's epoch gate (Task 6) can drop a stale fire.
/// </summary>
public sealed class EscalationDispatchStep : StepBodyAsync
{
    private readonly IStatechartDispatcher _dispatcher;

    public EscalationDispatchStep(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        var data = (JsonObject)ctx.Workflow.Data;
        var entityId = data["entityId"]!.GetValue<string>();
        var landed = data["landed"]!.AsObject();
        var type = landed["type"]!.GetValue<string>();
        var armedSeq = landed["armedSeq"]!.GetValue<long>();

        await _dispatcher.Dispatch(entityId, new StateEvent(type, ArmedSeq: armedSeq)).ConfigureAwait(false);

        return ExecutionResult.Next();
    }
}
