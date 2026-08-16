using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// The <c>parallel</c> container shape -- multi-branch fan-out. Wraps a stock
/// <see cref="WorkflowCore.Primitives.Sequence"/> <see cref="WorkflowStep{TStepBody}"/> whose
/// <see cref="WorkflowStep.Children"/> hold each branch's first step id: the stock fan-out, since
/// <c>ExecutionResultProcessor</c> spawns one pointer per branch value x child, and
/// <see cref="WorkflowCore.Primitives.Sequence"/> branches with a single item -- so N children = N
/// concurrent branch pointers. Branch steps are PLAIN <see cref="Steps.SchemaStep{TInput,TOutput}"/>s,
/// bind-from-Data (read-only, whole-document), forced <see cref="SchemaStepOutputMode.Discarded"/> --
/// side-effect-only, unlike an <c>if</c>/<c>while</c> body which may write Data.
/// </summary>
/// <remarks>
/// Unlike <see cref="IfStrategy"/>/<see cref="WhileStrategy"/> (single body list), a parallel
/// container's presence marker is <see cref="StepDefinition.Branches"/> (a list of branch lists), and
/// its own cross-branch/outside-branch routing is validated once by
/// <see cref="ContainerBodyRouting.Validate"/> in the orchestrator -- this strategy does not
/// re-validate routing, only its own shape (<see cref="ValidateParallelShape"/>).
/// </remarks>
internal sealed class ParallelStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Branches is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) =>
        step.Branches?.SelectMany(b => b) ?? Enumerable.Empty<StepDefinition>();

    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Branches is not null)
            {
                ValidateParallelShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateParallelShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<Sequence>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
        };

        // Stock fan-out: one Child per branch (its first step). ExecutionResultProcessor spawns a
        // pointer per branchValue x child; Sequence branches with a single item, so N children = N
        // concurrent branch pointers.
        foreach (var branch in step.Branches!)
        {
            container.Children.Add(ctx.IdsByStringId[branch[0].Id]);
        }

        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': parallel step '{step.Id}' declares next '{step.Next}', " +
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

        // Branch steps: plain SchemaSteps, bind-from-Data (read-only), side-effect-only (Discarded).
        foreach (var branch in step.Branches!)
        {
            foreach (var branchDef in branch)
            {
                var bodyType = stepTypes.Resolve(branchDef.StepType);
                var bodyStep = SchemaStepBuilder.BuildStep(
                    bodyType, ctx.IdsByStringId[branchDef.Id], branchDef, ctx.Binder, ctx.IdsByStringId,
                    ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);
                StepInputs.AddConstantObjectInput(
                    bodyStep, bodyType, nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);
                ctx.Definition.Steps.Add(bodyStep);
            }
        }
    }

    private static void ValidateParallelShape(StepDefinition step, string workflowId)
    {
        if (!string.Equals(step.StepType, "parallel", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': parallel step '{step.Id}' declares stepType '{step.StepType}' " +
                "-- a parallel container's stepType must be the literal 'parallel'.");
        }

        if (step.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(step.OutcomeFrom))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{step.Id}' declares 'parallel' and also " +
                "'outcomes'/'outcomeFrom' -- a parallel is a container, not a branch point.");
        }

        if (step.Branches is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': parallel step '{step.Id}' has no 'branches' -- a parallel must " +
                "declare at least one branch.");
        }

        foreach (var branch in step.Branches)
        {
            if (branch is not { Count: > 0 })
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': parallel step '{step.Id}' has an empty branch -- every " +
                    "branch must declare at least one step.");
            }

            foreach (var branchDef in branch)
            {
                if (branchDef.Foreach is not null || branchDef.If is not null
                    || branchDef.While is not null || branchDef.Branches is not null)
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchDef.Id}' declares a nested " +
                        "container -- v1 parallel branches are leaf-only.");
                }

                if (branchDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(branchDef.OutcomeFrom))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchDef.Id}' declares 'outcomes'/" +
                        "'outcomeFrom' -- v1 parallel branches are leaf-only (no branching inside a branch).");
                }

                if (!string.IsNullOrEmpty(branchDef.OutputPath))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchDef.Id}' declares 'outputPath' " +
                        "-- v1 parallel branches are side-effect-only and must not write output back into the " +
                        "document (concurrent writes would race).");
                }
            }
        }
    }
}
