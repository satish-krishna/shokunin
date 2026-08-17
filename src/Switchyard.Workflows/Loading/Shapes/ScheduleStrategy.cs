using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// The <c>schedule</c> container shape -- a fire-and-forget DEFERRED BLOCK, wired as a sibling
/// FAN-OUT branch (the exact <see cref="WorkflowCore.Primitives.Sequence"/>
/// <see cref="WorkflowStep{TStepBody}"/> fan-out mechanism <see cref="ParallelStrategy"/> uses, and
/// the exact shape <c>ScheduleFanoutProofTests</c> -- Task 7 of the timer-primitives arc -- proved
/// GREEN on Mongo: detached (the main flow never waits on the interval) AND durable (the parked
/// deferred branch survives a host restart and still fires on schedule)).
/// </summary>
/// <remarks>
/// <para>
/// UNLIKE every other container shape in this loader (<see cref="RecurStrategy"/>,
/// <see cref="Shapes.ForeachStrategy"/>, <see cref="Shapes.IfStrategy"/>, <see cref="Shapes.WhileStrategy"/> --
/// each of which builds exactly ONE physical <see cref="WorkflowStep"/> per JSON container step, at the
/// ONE integer id <see cref="LoadContext.IdsByStringId"/> already reserved for it), a <c>schedule</c>
/// block needs TWO physical steps to express its fork: a <see cref="WorkflowStep{TStepBody}"/> of
/// <see cref="WorkflowCore.Primitives.Sequence"/> (the FORK, occupying the JSON step's own reserved id
/// -- so anything routing INTO this schedule step by id lands on the fork) whose
/// <see cref="WorkflowStep.Children"/> are exactly two SIBLING branch pointers: (1) the resolved `next`
/// step, and (2) a second, freshly-minted <see cref="WorkflowStep{TStepBody}"/> of
/// <see cref="WorkflowCore.Primitives.Schedule"/> itself (whose OWN single child is the `do` block's
/// first body step). Because the fork's two children spawn two INDEPENDENT concurrent execution
/// pointers (the same "N children = N concurrent branch pointers" mechanism
/// <see cref="ParallelStrategy"/>'s own remarks document), `next` is NEVER downstream of the deferred
/// block's own sleep-and-run lifecycle -- it proceeds the moment the fork itself completes (immediately;
/// <see cref="WorkflowCore.Primitives.Sequence"/> is a stock no-op body), while the Schedule branch
/// parks for its own interval independently, on its own pointer.
/// </para>
/// <para>
/// The second physical step's id cannot come from <see cref="LoadContext.IdsByStringId"/> -- that map
/// only ever reserves ONE flat-list slot per JSON step (the same 1-id-per-JSON-step convention every
/// other container strategy relies on), and nothing in the JSON authors this second step directly, so
/// there is no string id to look one up by. <see cref="LoadContext.NextSyntheticId"/> exists
/// specifically for this: a counter seeded to a value strictly ABOVE every id
/// <see cref="LoadContext.IdsByStringId"/> could ever resolve, so a minted id can never collide with a
/// JSON-declared step's id (see that property's own remarks for why its later interplay with
/// <see cref="SwitchyardDefinitionLoader.AppendUnmatchedOutcomeGuards"/>'s own synthetic ids is also
/// collision-free).
/// </para>
/// <para>
/// <see cref="WorkflowStep.ErrorBehavior"/> is forced to <see cref="WorkflowErrorHandling.Terminate"/>
/// ONLY on the inner <see cref="WorkflowCore.Primitives.Schedule"/> step (a bad interval --
/// <see cref="IntervalBinding.ToTimeSpan"/> throws -- must end the INSTANCE Terminated rather than
/// falling into native workflow-core's own default of uncapped Retry, ADR-0009's trap, mirroring
/// <see cref="RecurStrategy"/>/<see cref="DelayStrategy"/>). The FORK step carries no interval-resolution
/// risk of its own (a stock <see cref="WorkflowCore.Primitives.Sequence"/> body never throws), so it is
/// left at workflow-core's own default.
/// </para>
/// <para>
/// Body semantics mirror <see cref="RecurStrategy"/> exactly (including the Task 5 fix): the `do`
/// block is LEAF-ONLY, SIDE-EFFECT-ONLY, and BIND-FROM-DATA (<c>BindsFromItem=false</c> -- a schedule
/// body runs concurrently with the main flow on its own detached pointer, there is no per-item slot to
/// bind from), <c>OutputMode=Discarded</c> (no write-back Input is wired), and a body step declaring
/// <c>outputPath</c> is REJECTED at load time -- <c>SchemaStep.WriteOutput</c> short-circuits on
/// <c>OutputMode.Discarded</c> before ever consulting <c>OutputPath</c>, so an accepted-but-ignored
/// <c>outputPath</c> would be a SILENT NO-OP, exactly the failure shape this codebase forbids.
/// </para>
/// </remarks>
internal sealed class ScheduleStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Schedule is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => step.Do ?? Enumerable.Empty<StepDefinition>();

    /// <summary>
    /// Reproduces the same pre-pass ordering <see cref="RecurStrategy.ValidateDefinition"/>/
    /// <see cref="Shapes.ForeachStrategy.ValidateDefinition"/> established: every <c>schedule</c>
    /// container's own shape is validated here, BEFORE the cross-container body-routing check
    /// (<see cref="ContainerBodyRouting.Validate"/>, run once by the orchestrator across all container
    /// kinds). NO body-routing here -- that is exclusively orchestrator-owned.
    /// </summary>
    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Schedule is not null)
            {
                ValidateScheduleShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateScheduleShape(step, ctx.WorkflowId);

        // The FORK occupies the JSON step's own reserved id -- anything routing INTO this schedule
        // step by id (a top-level `next`/outcome/default elsewhere in the workflow) lands here.
        var forkId = ctx.IdsByStringId[step.Id];

        // The deferred WorkflowStep<Schedule> itself has no JSON-reserved id (see this class's own
        // remarks) -- minted from the synthetic-id namespace, strictly above every flat-reserved id.
        var scheduleStepId = ctx.NextSyntheticId++;

        var fork = new WorkflowStep<Sequence>
        {
            Id = forkId,
            Name = step.Id,
            ExternalId = step.Id,
        };

        // Sibling fan-out, in the SAME order ScheduleFanoutProofTests.BuildScheduleFanoutDefinition
        // wires it (main-continuation branch first, schedule branch second) -- order has no functional
        // effect (ExecutionResultProcessor spawns one pointer per child, all concurrent), kept only for
        // fidelity to the proven shape.
        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': schedule step '{step.Id}' declares next '{step.Next}', " +
                    "which does not match any step id in this workflow.");
            }

            fork.Children.Add(nextIntId);
        }

        fork.Children.Add(scheduleStepId);

        ctx.Definition.Steps.Add(fork);

        var scheduleBody = new WorkflowStep<Schedule>
        {
            Id = scheduleStepId,
            Name = $"{step.Id}::deferred",
            ExternalId = $"{step.Id}::deferred",
            // A bad interval (IntervalBinding.ToTimeSpan throws) must end the INSTANCE Terminated --
            // never workflow-core's own default of uncapped Retry (ADR-0009). The fork itself carries
            // no such risk (a stock Sequence body never throws), so this is set here only.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        IntervalBinding.AddInterval<Schedule>(
            scheduleBody, nameof(Schedule.Interval), step.Schedule!, ctx.Binder, ctx.WorkflowId, step.Id);

        var body = step.Do!;
        scheduleBody.Children.Add(ctx.IdsByStringId[body[0].Id]);

        ctx.Definition.Steps.Add(scheduleBody);

        // Body steps: normal SchemaSteps, but LEAF-ONLY/SIDE-EFFECT-ONLY and BIND-FROM-DATA -- see
        // this class's remarks (mirrors RecurStrategy's identical body layering).
        foreach (var bodyDef in body)
        {
            var bodyType = stepTypes.Resolve(bodyDef.StepType);
            var bodyStep = SchemaStepBuilder.BuildStep(
                bodyType, ctx.IdsByStringId[bodyDef.Id], bodyDef, ctx.Binder, ctx.IdsByStringId,
                ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);

            StepInputs.AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.BindsFromItem), false);
            StepInputs.AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);

            ctx.Definition.Steps.Add(bodyStep);
        }
    }

    /// <summary>
    /// Structural, schema-independent validation for the <c>schedule</c> shape -- mirrors
    /// <see cref="RecurStrategy"/>'s <c>ValidateRecurShape</c> exactly, minus the <c>until</c> stop
    /// predicate (a schedule has no loop, it fires once): no literal <c>stepType</c> marker check
    /// (<c>schedule</c> presence alone is the shape marker), <c>schedule</c> interval required,
    /// non-empty <c>do</c>, a timer is not a branch point (<c>outcomes</c>/<c>outcomeFrom</c>/
    /// <c>default</c> rejected), and leaf-only bodies (no nested foreach/if/while/recur/schedule).
    /// </summary>
    private static void ValidateScheduleShape(StepDefinition step, string workflowId)
    {
        if (step.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(step.OutcomeFrom) || !string.IsNullOrEmpty(step.Default))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': schedule step '{step.Id}' declares outcomes/outcomeFrom/default. " +
                "A timer is not a branch point.");
        }

        if (string.IsNullOrWhiteSpace(step.Schedule))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': schedule step '{step.Id}' has an empty 'schedule' interval -- " +
                "it must name the deferred interval to wait before the 'do' block runs.");
        }

        if (step.Do is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': schedule step '{step.Id}' has an empty 'do' body -- " +
                "a schedule must declare at least one body step.");
        }

        foreach (var bodyDef in step.Do)
        {
            if (bodyDef.Foreach is not null || bodyDef.If is not null || bodyDef.While is not null
                || bodyDef.Recur is not null || bodyDef.Schedule is not null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': schedule body step '{bodyDef.Id}' declares its own " +
                    "'foreach'/'if'/'while'/'recur'/'schedule' -- nested containers are not supported in v1 (leaf-only bodies).");
            }

            if (bodyDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(bodyDef.OutcomeFrom))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': schedule body step '{bodyDef.Id}' declares 'outcomes'/" +
                    "'outcomeFrom' -- v1 schedule bodies are leaf-only (no branching inside a deferred block).");
            }

            if (!string.IsNullOrEmpty(bodyDef.OutputPath))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': schedule body step '{bodyDef.Id}' declares 'outputPath' -- v1 " +
                    "schedule bodies are side-effect-only and must not write output back into the document. " +
                    "('outputPath' on a body step is reserved for a future per-item write-back feature.)");
            }
        }
    }
}
