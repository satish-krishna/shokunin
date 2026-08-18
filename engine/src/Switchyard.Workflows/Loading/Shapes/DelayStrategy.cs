using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// The <c>delay</c> leaf shape -- a stock <see cref="WorkflowCore.Primitives.Delay"/>
/// <see cref="WorkflowStep{TStepBody}"/> wrapping a single <c>TimeSpan Period</c>, wired via
/// <see cref="IntervalBinding.AddInterval{TStepBody}"/> (literal-or-binder-path, exactly as
/// <see cref="IfStrategy"/>'s predicate is wired via <see cref="PredicateCondition"/>). Unlike
/// <see cref="IfStrategy"/>/<see cref="ForeachStrategy"/>, this is a LEAF, not a container: no
/// <c>Do</c> body, no <see cref="ChildSteps"/> contribution, <see cref="Build"/> adds exactly one
/// <see cref="WorkflowStep"/>. <see cref="WorkflowStep.ErrorBehavior"/> is forced to
/// <see cref="WorkflowErrorHandling.Terminate"/> so a bad interval (unparseable, absent, or negative
/// -- <see cref="IntervalBinding.ToTimeSpan"/> throws for all three) ends the INSTANCE Terminated
/// rather than falling into native workflow-core's own default of uncapped Retry (ADR-0009's trap).
/// </summary>
/// <remarks>
/// A delay step is never a branch point (<c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> are
/// rejected -- "a timer is not a branch point") and never carries a body (<c>do</c> is rejected --
/// "a delay is a leaf pause with no body"). The post-delay continuation is the same null-matching
/// <see cref="ValueOutcome"/> shape every leaf step uses for <c>next</c> (copied from
/// <see cref="IfStrategy.Build"/>'s post-container continuation, which is itself the same shape
/// <see cref="SchemaStepBuilder.BuildStep"/> uses for a plain leaf's <c>next</c>).
/// </remarks>
internal sealed class DelayStrategy : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Delay is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => Enumerable.Empty<StepDefinition>();

    /// <summary>
    /// Reproduces the same pre-pass ordering <see cref="ForeachStrategy.ValidateDefinition"/>/
    /// <see cref="IfStrategy.ValidateDefinition"/> established: every <c>delay</c> step's own shape is
    /// validated here, before <see cref="Build"/> runs for any step.
    /// </summary>
    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Delay is not null)
            {
                ValidateDelayShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateDelayShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<Delay>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
            // A bad interval (IntervalBinding.ToTimeSpan throws) must end the INSTANCE Terminated --
            // never workflow-core's own default of uncapped Retry (ADR-0009).
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        IntervalBinding.AddInterval<Delay>(container, nameof(Delay.Period), step.Delay!, ctx.Binder, ctx.WorkflowId, step.Id);

        // Post-delay continuation (leaf shape): null-matching ValueOutcome -> `next`, if any --
        // identical to IfStrategy's post-container continuation and to SchemaStepBuilder.BuildStep's
        // plain-leaf `next` shape (ExecutionResult.Next() sets OutcomeValue = null; a hand-built
        // definition only advances through a matching Outcome).
        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': delay step '{step.Id}' declares next '{step.Next}', " +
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
    }

    /// <summary>
    /// Structural, schema-independent validation for the <c>delay</c> shape -- a timer is not a
    /// branch point (<c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> rejected) and a delay is a leaf
    /// pause with no body (<c>do</c> rejected).
    /// </summary>
    private static void ValidateDelayShape(StepDefinition step, string workflowId)
    {
        if (step.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(step.OutcomeFrom) || !string.IsNullOrEmpty(step.Default))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': delay step '{step.Id}' declares outcomes/outcomeFrom/default. " +
                "A timer is not a branch point.");
        }

        if (step.Do is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': delay step '{step.Id}' declares a 'do' body. " +
                "A delay is a leaf pause with no body.");
        }
    }
}
