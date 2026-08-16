using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// The <c>while</c> container shape -- unbounded (v1 has no max-iteration guard), terminate-on-non-bool.
/// Mirrors <see cref="IfStrategy"/>'s dispatch/build shape, but wraps a stock
/// <see cref="WorkflowCore.Primitives.While"/> instead of <see cref="WorkflowCore.Primitives.If"/>:
/// its <c>bool Condition</c> is wired via <see cref="PredicateCondition.BuildSource"/> and
/// RE-EVALUATED by workflow-core's own <c>While.Run</c> before each iteration, and its
/// <see cref="WorkflowStep.ErrorBehavior"/> is forced to <see cref="WorkflowErrorHandling.Terminate"/>
/// so a predicate that resolves to a non-boolean (<see cref="PredicateCondition.ToBool"/> throws)
/// ends the INSTANCE Terminated rather than stalling under native workflow-core's own default
/// (uncapped Retry, ADR-0009's trap).
/// </summary>
/// <remarks>
/// Unlike a <c>foreach</c> body (leaf-only, side-effect-only -- <see cref="ForeachStrategy"/>
/// rejects <c>outputPath</c> on a body step), a <c>while</c> body step is allowed to declare
/// <c>outputPath</c>: it binds AND WRITES Data, since the loop's own termination depends on the
/// body mutating the document so the re-evaluated predicate can eventually go false. Body steps here
/// are built PLAIN via <see cref="SchemaStepBuilder.BuildStep"/> with no <c>BindsFromItem</c>/
/// <c>OutputMode</c> override (contrast <see cref="ForeachStrategy"/>, which layers both on top for
/// its item-bound, side-effect-only body).
/// </remarks>
internal sealed class WhileStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.While is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => step.Do ?? Enumerable.Empty<StepDefinition>();

    /// <summary>
    /// Reproduces the same pre-pass ordering <see cref="ForeachStrategy.ValidateDefinition"/>
    /// established: every <c>while</c> container's own shape is validated here, BEFORE the
    /// cross-container body-routing check (<see cref="ContainerBodyRouting.Validate"/>, run once by
    /// the orchestrator across all container kinds). NO body-routing here -- that is exclusively
    /// orchestrator-owned now that it spans foreach/if/while.
    /// </summary>
    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.While is not null)
            {
                ValidateWhileShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateWhileShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<While>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
            // A non-bool predicate (PredicateCondition.ToBool throws) must end the INSTANCE
            // Terminated -- never workflow-core's own default of uncapped Retry (ADR-0009).
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        var conditionSource = PredicateCondition.BuildSource(ctx.Binder, ctx.WorkflowId, step.Id, step.While!);
        container.Inputs.Add(new MemberMapParameter(conditionSource, (Expression<Func<While, bool>>)(x => x.Condition)));

        var body = step.Do!;
        container.Children.Add(ctx.IdsByStringId[body[0].Id]);

        // Post-container continuation (leaf shape): null-matching ValueOutcome -> `next`, if any --
        // fires once the loop's condition finally evaluates false and the (possibly zero-iteration)
        // loop completes (workflow-core's own While.Run always emits ExecutionResult.Next() once
        // its branch completes).
        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': while step '{step.Id}' declares next '{step.Next}', " +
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

        // Body steps: PLAIN SchemaSteps -- unlike a foreach body, a while body binds (and may write)
        // whole-document Data, never a per-item slice; no BindsFromItem, no OutputMode override.
        foreach (var bodyDef in body)
        {
            var bodyType = stepTypes.Resolve(bodyDef.StepType);
            var bodyStep = SchemaStepBuilder.BuildStep(
                bodyType, ctx.IdsByStringId[bodyDef.Id], bodyDef, ctx.Binder, ctx.IdsByStringId,
                ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);
            ctx.Definition.Steps.Add(bodyStep);
        }
    }

    /// <summary>
    /// Structural, schema-independent validation for the <c>while</c> shape -- symmetric to
    /// <see cref="ForeachStrategy.ValidateForeachShape"/>, with two deliberate differences: the
    /// literal <c>stepType</c> marker is <c>"while"</c> (not <c>"foreach"</c>), the non-empty
    /// expression checked is <see cref="StepDefinition.While"/> (not <see cref="StepDefinition.Foreach"/>),
    /// and a body step's <c>outputPath</c> is NOT rejected here -- a while body binds AND WRITES
    /// Data (see this class's remarks), unlike a foreach body's side-effect-only leaf shape.
    /// </summary>
    private static void ValidateWhileShape(StepDefinition stepDefinition, string workflowId)
    {
        if (!string.Equals(stepDefinition.StepType, "while", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': while step '{stepDefinition.Id}' declares stepType " +
                $"'{stepDefinition.StepType}' -- a while container's stepType must be the literal " +
                "'while' (it is a marker, never resolved to a step class).");
        }

        if (stepDefinition.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(stepDefinition.OutcomeFrom))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares 'while' and also " +
                "'outcomes'/'outcomeFrom' -- a while is a container, not a branch point.");
        }

        if (string.IsNullOrWhiteSpace(stepDefinition.While))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': while step '{stepDefinition.Id}' has an empty 'while' " +
                "expression -- it must name the boolean predicate to evaluate.");
        }

        if (stepDefinition.Do is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': while step '{stepDefinition.Id}' has an empty 'do' body -- " +
                "a while must declare at least one body step.");
        }

        foreach (var bodyDef in stepDefinition.Do)
        {
            if (bodyDef.Foreach is not null || bodyDef.If is not null || bodyDef.While is not null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': while body step '{bodyDef.Id}' declares its own " +
                    "'foreach'/'if'/'while' -- nested containers are not supported in v1 (leaf-only bodies).");
            }

            if (bodyDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(bodyDef.OutcomeFrom))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': while body step '{bodyDef.Id}' declares 'outcomes'/" +
                    "'outcomeFrom' -- v1 while bodies are leaf-only (no branching inside a loop body).");
            }
        }
    }
}
