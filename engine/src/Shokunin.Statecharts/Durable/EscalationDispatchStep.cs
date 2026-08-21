using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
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
/// Neither <see cref="EscalationTimerWorkflow"/> nor the generic <c>EventWaitStep</c>/
/// <c>PublishEventStep</c> primitives it and this bridge are built from know any of this -- this one
/// step is where the escalation timer's generic mechanism meets the statechart's entity semantics.
/// </summary>
public sealed class EscalationDispatchStep : StepBodyAsync
{
    private readonly IStatechartDispatcher _dispatcher;

    public EscalationDispatchStep(IStatechartDispatcher dispatcher) => _dispatcher = dispatcher;

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        var data = (JObject)ctx.Workflow.Data;
        var entityId = data["entityId"]!.Value<string>()!;
        var landed = (JObject)data["landed"]!;
        var type = landed["type"]!.Value<string>()!;
        var armedSeq = landed["armedSeq"]!.Value<long>();

        await _dispatcher.Dispatch(entityId, new StateEvent(type, ArmedSeq: armedSeq)).ConfigureAwait(false);

        return ExecutionResult.Next();
    }
}
