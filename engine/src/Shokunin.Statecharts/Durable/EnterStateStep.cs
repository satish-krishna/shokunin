using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Diagnostics;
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
    private readonly StatechartCatalog _catalog;
    private readonly IActivityLauncher _launcher;
    private readonly IWorkflowHost _host;
    private readonly ILogger<EnterStateStep> _logger;

    public EnterStateStep(
        IServiceScopeFactory scopeFactory, StatechartCatalog catalog, IActivityLauncher launcher, IWorkflowHost host,
        ILogger<EnterStateStep> logger)
    {
        _scopeFactory = scopeFactory;
        _catalog = catalog;
        _launcher = launcher;
        _host = host;
        _logger = logger;
    }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        // Yield before any synchronous IEntityStore I/O so a synchronously-completed
        // GetWorkflowInstance in WorkflowCore's QueueConsumer.Execute never runs this step's
        // blocking store calls on the single dequeue-loop thread (issue #50).
        await Task.Yield();

        // A detached copy, not a view: this step only READS the hand-off, so it never needs a
        // write-back. ApplyTransitionStep's Complete already persisted PostWriteSeq onto the
        // instance data before the split-step's persistence boundary.
        var input = StateEventInput.From(ctx);

        // ApplyTransitionStep no-op'd (unhandled event, no write) -- nothing was entered.
        if (input.PostWriteSeq is null)
            return ExecutionResult.Next();

        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        var entity = store.Load(input.EntityId)
            ?? throw new InvalidOperationException($"Entity '{input.EntityId}' not found.");

        // Same resolution as ApplyTransitionStep: the entity's pin, not an injected definition.
        var def = (await _catalog.Get(entity, ctx.CancellationToken).ConfigureAwait(false)).Definition;
        var target = def.States[entity.State];

        // Launch the state's entry activity (for both non-terminal and terminal states; a terminal
        // state closes once its activity settles).
        if (target.Activity is not null)
            await _launcher.Launch(target.Activity, entity).ConfigureAwait(false);

        // Task 7 (ADR-0019): a non-terminal target that declares a deadline arms an escalation
        // timer racing the decision.
        if (!target.Terminal && target.Deadline is not null)
        {
            await EscalationArming.ArmPair(
                _host,
                input.EntityId,
                entity.State,
                input.PostWriteSeq!.Value,
                target.Deadline.After,
                target.Deadline.Emit,
                _logger).ConfigureAwait(false);
        }

        return ExecutionResult.Next();
    }
}
