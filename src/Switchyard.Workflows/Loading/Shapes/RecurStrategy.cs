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
/// The <c>recur</c> container shape -- repeat-until, terminate-on-non-bool. A stock
/// <see cref="WorkflowCore.Primitives.Recur"/> <see cref="WorkflowStep{TStepBody}"/> whose
/// <c>TimeSpan Interval</c> is wired via <see cref="IntervalBinding.AddInterval{TStepBody}"/> (the
/// exact literal-or-binder-path mechanism <see cref="DelayStrategy"/> uses for <c>Delay.Period</c>)
/// and whose <c>bool StopCondition</c> is wired via <see cref="PredicateCondition.BuildSource"/> (the
/// exact mechanism <see cref="WhileStrategy"/> uses for <c>While.Condition</c>) -- <c>Recur</c> is,
/// structurally, a timer-gated <c>While</c>: it re-evaluates <c>StopCondition</c> before each
/// iteration and stops once it resolves true, sleeping <c>Interval</c> between iterations. Like
/// <see cref="DelayStrategy"/>, this does NOT check a literal <c>stepType</c> marker (unlike
/// foreach/if/while, whose <c>stepType</c> IS the shape marker) -- <c>recur</c> presence alone
/// (<see cref="StepDefinition.Recur"/> non-null) makes this a recur container, and <c>stepType</c>
/// stays free for the fixture author's own convention (test fixtures across this arc use
/// <c>"noop"</c>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="WorkflowStep.ErrorBehavior"/> is forced to <see cref="WorkflowErrorHandling.Terminate"/>
/// so a bad interval (<see cref="IntervalBinding.ToTimeSpan"/> throws) or a non-bool
/// <c>StopCondition</c> resolution (<see cref="PredicateCondition.ToBool"/> throws) ends the INSTANCE
/// Terminated rather than falling into native workflow-core's own default of uncapped Retry
/// (ADR-0009's trap) -- the same reasoning <see cref="DelayStrategy"/>/<see cref="WhileStrategy"/>
/// already apply.
/// </para>
/// <para>
/// UNLIKE a <c>while</c>/<c>if</c> body (which binds AND may write whole-document Data) and UNLIKE a
/// <c>foreach</c> body (which is item-bound, <c>BindsFromItem=true</c>), a <c>recur</c> body is
/// LEAF-ONLY, SIDE-EFFECT-ONLY, and BIND-FROM-DATA: it binds its input slice from the whole Data
/// document (<c>BindsFromItem=false</c> -- there is no per-item slot, mirroring
/// <see cref="ForeachStrategy"/>'s <c>OutputMode.Discarded</c> layering but WITHOUT the item-bound
/// half), and a body step declaring <c>outputPath</c> is REJECTED at load time (mirroring
/// <see cref="ForeachStrategy.ValidateForeachShape"/>'s identical rejection) -- because
/// <c>SchemaStep.WriteOutput</c> short-circuits on <c>OutputMode.Discarded</c> before ever
/// consulting <c>OutputPath</c>, an accepted-but-ignored <c>outputPath</c> would be a SILENT NO-OP
/// (the field parses, no error, the write-back the author expected never happens) -- exactly the
/// silent-failure shape this codebase forbids, so it is caught at <see cref="ValidateRecurShape"/>
/// instead. A body step's own <c>Run</c> may still mutate <c>Data</c> directly (e.g. incrementing a
/// counter, flipping a "done" flag) -- that is how the loop makes progress toward <c>until</c>;
/// "side-effect-only" only means the loader itself never wires a write-back Input, not that the body
/// is inert.
/// </para>
/// </remarks>
internal sealed class RecurStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Recur is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => step.Do ?? Enumerable.Empty<StepDefinition>();

    /// <summary>
    /// Reproduces the same pre-pass ordering <see cref="ForeachStrategy.ValidateDefinition"/>/
    /// <see cref="DelayStrategy.ValidateDefinition"/> established: every <c>recur</c> container's own
    /// shape is validated here, BEFORE the cross-container body-routing check
    /// (<see cref="ContainerBodyRouting.Validate"/>, run once by the orchestrator across all container
    /// kinds). NO body-routing here -- that is exclusively orchestrator-owned.
    /// </summary>
    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Recur is not null)
            {
                ValidateRecurShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateRecurShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<Recur>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
            // A bad interval or a non-bool StopCondition (both throw) must end the INSTANCE
            // Terminated -- never workflow-core's own default of uncapped Retry (ADR-0009).
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        IntervalBinding.AddInterval<Recur>(
            container, nameof(Recur.Interval), step.Recur!.Every!, ctx.Binder, ctx.WorkflowId, step.Id);

        var stopSource = PredicateCondition.BuildSource(ctx.Binder, ctx.WorkflowId, step.Id, step.Recur!.Until!);
        container.Inputs.Add(new MemberMapParameter(stopSource, (Expression<Func<Recur, bool>>)(x => x.StopCondition)));

        var body = step.Do!;
        container.Children.Add(ctx.IdsByStringId[body[0].Id]);

        // Post-loop continuation (leaf shape): null-matching ValueOutcome -> `next`, if any -- fires
        // once StopCondition finally resolves true and the loop completes (workflow-core's own
        // Recur.Run always emits ExecutionResult.Next() once its branch completes).
        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': recur step '{step.Id}' declares next '{step.Next}', " +
                    "which does not match any step id in this workflow.");
            }

            container.Outcomes.Add(new ValueOutcome
            {
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = step.Next,
            });
        }

        ctx.Definition.Steps.Add(container);

        // Body steps: normal SchemaSteps, but LEAF-ONLY/SIDE-EFFECT-ONLY and BIND-FROM-DATA -- unlike
        // a foreach body (item-bound, BindsFromItem=true), a recur body has no per-item slot, so
        // BindsFromItem is explicitly false (binds its input slice from the whole Data document, same
        // as an if/while body); unlike an if/while body, OutputMode is Discarded (no outputPath
        // write-back is wired) -- the same Discarded layering ForeachStrategy applies to its own body,
        // minus the item-bound half.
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
    /// Structural, schema-independent validation for the <c>recur</c> shape: no literal
    /// <c>stepType</c> marker check (see this class's remarks -- <c>recur</c> presence alone is the
    /// shape marker, like <see cref="DelayStrategy"/>), <c>recur.every</c>/<c>recur.until</c> both
    /// required, non-empty <c>do</c>, a timer is not a branch point
    /// (<c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> rejected), and leaf-only bodies (no nested
    /// foreach/if/while/recur).
    /// </summary>
    private static void ValidateRecurShape(StepDefinition step, string workflowId)
    {
        if (step.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(step.OutcomeFrom) || !string.IsNullOrEmpty(step.Default))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': recur step '{step.Id}' declares outcomes/outcomeFrom/default. " +
                "A timer is not a branch point.");
        }

        if (string.IsNullOrWhiteSpace(step.Recur!.Every))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': recur step '{step.Id}' has an empty 'recur.every' interval -- " +
                "it must name the iteration interval to wait between passes.");
        }

        if (string.IsNullOrWhiteSpace(step.Recur.Until))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': recur step '{step.Id}' has an empty 'recur.until' expression -- " +
                "it must name the boolean stop predicate to evaluate before each pass.");
        }

        if (step.Do is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': recur step '{step.Id}' has an empty 'do' body -- " +
                "a recur must declare at least one body step.");
        }

        foreach (var bodyDef in step.Do)
        {
            if (bodyDef.Foreach is not null || bodyDef.If is not null || bodyDef.While is not null || bodyDef.Recur is not null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': recur body step '{bodyDef.Id}' declares its own " +
                    "'foreach'/'if'/'while'/'recur' -- nested containers are not supported in v1 (leaf-only bodies).");
            }

            if (bodyDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(bodyDef.OutcomeFrom))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': recur body step '{bodyDef.Id}' declares 'outcomes'/" +
                    "'outcomeFrom' -- v1 recur bodies are leaf-only (no branching inside a loop body).");
            }

            if (!string.IsNullOrEmpty(bodyDef.OutputPath))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': recur body step '{bodyDef.Id}' declares 'outputPath' -- v1 " +
                    "recur bodies are side-effect-only and must not write output back into the document. " +
                    "('outputPath' on a body step is reserved for a future per-item write-back feature.)");
            }
        }
    }
}
