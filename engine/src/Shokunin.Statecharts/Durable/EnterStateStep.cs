using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The side-effecting half of one transition (ADR-0014 split-step, ADR-0015): launches the target
/// state's activity, and (Task 7) arms the escalation timer if the target declares a deadline. This
/// is its OWN step, downstream of <see cref="ApplyTransitionStep"/>'s single write, specifically so
/// that recovery after a crash between the write and this step re-runs only the side effect, never
/// the write itself (the write's <c>seq</c> fence makes it safe to re-run standalone; the launch is
/// idempotency-sensitive in a different way -- Task 8's recovery proof, not this step's job).
/// </summary>
public sealed class EnterStateStep : StepBodyAsync
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StatechartDefinition _def;
    private readonly IActivityLauncher _launcher;

    public EnterStateStep(IServiceScopeFactory scopeFactory, StatechartDefinition def, IActivityLauncher launcher)
    {
        _scopeFactory = scopeFactory;
        _def = def;
        _launcher = launcher;
    }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        var input = (StateEventInput)ctx.Workflow.Data;

        // ApplyTransitionStep no-op'd (unhandled event, no write) -- nothing was entered.
        if (input.ArmedSeq is null)
            return ExecutionResult.Next();

        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        var entity = store.Load(input.EntityId)
            ?? throw new InvalidOperationException($"Entity '{input.EntityId}' not found.");

        var target = _def.States[entity.State];

        // A terminal target never launches an activity, mirroring StatechartRuntime.Drain/Create.
        if (!target.Terminal && target.Activity is not null)
            await _launcher.Launch(target.Activity, entity).ConfigureAwait(false);

        // TODO(Task 7): if the target state declares a deadline (StateDefinition does not yet carry
        // a Deadline field -- Task 7 adds it), arm the escalation timer here, e.g.:
        //   await _host.StartWorkflow("escalation-timer", new EscalationTimerInput { ... });
        // This is the arming call site the escalation-timer plan hooks into; not built here.

        return ExecutionResult.Next();
    }
}
