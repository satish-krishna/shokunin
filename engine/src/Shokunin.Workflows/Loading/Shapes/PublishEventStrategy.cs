using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Shokunin.Workflows.Steps;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Loading.Shapes;

/// <summary>
/// The <c>publishEvent</c> leaf shape -- a <see cref="PublishEventStep"/> <see cref="WorkflowStep{TStepBody}"/>
/// wrapping an event name (constant), event key (literal-or-binder-path, wired via
/// <see cref="EventKeyBinding.AddEventKey{TStepBody}"/>, the same shape <see cref="WaitForStrategy"/>
/// uses for its own event key), and an optional payload path (constant). Like
/// <see cref="WaitForStrategy"/>, this is a LEAF, not a container: no <c>Do</c> body, no
/// <see cref="ChildSteps"/> contribution, <see cref="Build"/> adds exactly one
/// <see cref="WorkflowStep"/>. <see cref="WorkflowStep.ErrorBehavior"/> is forced to
/// <see cref="WorkflowErrorHandling.Terminate"/> so a bad event-key path (<see cref="EventKeyBinding.Coerce"/>
/// throws) ends the INSTANCE Terminated rather than falling into native workflow-core's own default of
/// uncapped Retry (ADR-0009's trap).
/// </summary>
/// <remarks>
/// A publishEvent step is never a branch point (<c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> are
/// rejected -- branching happens in a downstream step) and never carries a body (<c>do</c> is rejected
/// -- "a publishEvent is a leaf emit"). The post-emit continuation is the same null-matching
/// <see cref="ValueOutcome"/> shape every leaf step uses for <c>next</c> (copied from
/// <see cref="WaitForStrategy.Build"/>'s post-wait continuation).
/// </remarks>
internal sealed class PublishEventStrategy : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.PublishEvent is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => Enumerable.Empty<StepDefinition>();

    /// <summary>
    /// Reproduces the same pre-pass ordering <see cref="WaitForStrategy.ValidateDefinition"/> established:
    /// every <c>publishEvent</c> step's own shape is validated here, before <see cref="Build"/> runs for
    /// any step.
    /// </summary>
    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.PublishEvent is not null)
            {
                ValidatePublishEventShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidatePublishEventShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<PublishEventStep>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
            // A bad event-key path (Coerce throws) must end the INSTANCE Terminated, never
            // workflow-core's uncapped Retry default (ADR-0009), like every other shape here.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        StepInputs.AddConstantObjectInput(container, typeof(PublishEventStep), nameof(PublishEventStep.EventName), step.PublishEvent!.Event);
        EventKeyBinding.AddEventKey<PublishEventStep>(container, nameof(PublishEventStep.EventKey), step.PublishEvent!.Key, ctx.Binder, ctx.WorkflowId, step.Id);
        if (!string.IsNullOrEmpty(step.PublishEvent!.Payload))
        {
            StepInputs.AddConstantObjectInput(container, typeof(PublishEventStep), nameof(PublishEventStep.PayloadPath), step.PublishEvent!.Payload);
        }

        // Post-emit continuation (leaf shape): null-matching ValueOutcome -> `next`, identical to
        // WaitForStrategy's post-wait continuation.
        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': publishEvent step '{step.Id}' declares next '{step.Next}', " +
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
    /// Structural, schema-independent validation for the <c>publishEvent</c> shape -- not a branch
    /// point (<c>outcomes</c>/<c>outcomeFrom</c>/<c>default</c> rejected) and a leaf emit with no body
    /// (<c>do</c> rejected).
    /// </summary>
    private static void ValidatePublishEventShape(StepDefinition step, string workflowId)
    {
        if (step.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(step.OutcomeFrom) || !string.IsNullOrEmpty(step.Default))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': publishEvent step '{step.Id}' declares outcomes/outcomeFrom/default. " +
                "A publishEvent is a leaf that emits and continues; branch on it in a downstream step.");
        }
        if (step.Do is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': publishEvent step '{step.Id}' declares a 'do' body. A publishEvent is a leaf emit.");
        }
    }
}
