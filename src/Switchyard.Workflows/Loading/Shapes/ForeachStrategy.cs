using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// The <c>foreach</c> container shape -- moved verbatim out of
/// <see cref="SwitchyardDefinitionLoader"/> (its <c>BuildForeachStep</c>,
/// <c>ValidateForeachShape</c>, <c>ValidateForeachBodyRouting</c>) as the loader's dispatch is
/// routed through <see cref="IStepShapeStrategy"/>. See those original members' remarks
/// (now below) for the full rationale; this move changes only how state is threaded in
/// (constructor-captured deps + <see cref="LoadContext"/> instead of raw parameters), never the
/// logic itself.
/// </summary>
internal sealed class ForeachStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Foreach is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => step.Do ?? Enumerable.Empty<StepDefinition>();

    /// <summary>
    /// Reproduces <c>SwitchyardDefinitionLoader.Load</c>'s exact pre-Task-3 order: every
    /// foreach container's own shape is validated as a pre-pass, BEFORE the cross-container
    /// body-routing check (<see cref="ContainerBodyRouting.Validate"/>, now orchestrator-owned --
    /// see <see cref="SwitchyardDefinitionLoader"/>'s remarks for why a container that is itself
    /// malformed must be reported with its own diagnostic, not shadowed by the body-routing check).
    /// </summary>
    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Foreach is not null)
            {
                ValidateForeachShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        BuildForeachStep(
            ctx.Definition, step, ctx.Binder, ctx.IdsByStringId, ctx.WorkflowId, ctx.WorkflowVersion,
            stepTypes, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);
    }

    /// <summary>
    /// Builds a <c>foreach</c> container step -- a stock <see cref="WorkflowCore.Primitives.Foreach"/>
    /// <see cref="WorkflowStep{TStepBody}"/> whose <c>Collection</c> is wired via the spike's
    /// <c>Expression.Call(binder.Select)</c> delegate (reading <see cref="StepDefinition.Foreach"/>
    /// from the PARENT document, never item-mode), plus its <see cref="StepDefinition.Do"/> body
    /// steps -- normal <c>SchemaStep</c>-based <see cref="WorkflowStep"/>s built via the existing
    /// <see cref="SchemaStepBuilder.BuildStep"/>, with <c>BindsFromItem=true</c>/<c>OutputMode=Discarded</c> layered on
    /// top as two more constant Inputs. <c>stepType</c> on the container itself is a marker only
    /// (validated, never resolved to a step class -- see <see cref="ValidateForeachShape"/>).
    /// </summary>
    private static void BuildForeachStep(
        WorkflowDefinition definition,
        StepDefinition stepDefinition,
        IPathBinder resolvedBinder,
        IReadOnlyDictionary<string, int> idsByStringId,
        string workflowId,
        int workflowVersion,
        IStepTypeRegistry stepTypes,
        IStepErrorPolicyStore stepErrorPolicyStore,
        IStepSchemaProvider schemaProvider,
        IServiceProviderIsService serviceProviderIsService,
        List<PendingUnmatchedOutcomeGuard> pendingGuards)
    {
        ValidateForeachShape(stepDefinition, workflowId);

        var containerId = idsByStringId[stepDefinition.Id];
        var container = new WorkflowStep<Foreach>
        {
            Id = containerId,
            Name = stepDefinition.Id,
            ExternalId = stepDefinition.Id,
        };

        // Collection: (object data) => (IEnumerable)binder.Select((JObject)data, "<foreach expr>") ??
        // Array.Empty<object>(). Both IPathBinder implementations (JsonPathBinder, JmesPathBinder)
        // return a real C# null for a no-match path at runtime -- an absent/missing collection is an
        // everyday case, not an error, and stock Foreach.Run's `Collection.Cast<object>()` throws a
        // NullReferenceException on a null Collection. With no `onError` declared that NRE runs under
        // native workflow-core's UNCAPPED retry (ADR-0009): a silent stall, never Complete, never
        // Terminated. Coalescing to an empty IEnumerable makes a missing/empty array iterate zero
        // times instead, matching a leaf's "no items to process" the same way an empty array already
        // does.
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(resolvedBinder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(stepDefinition.Foreach, typeof(string)));
        var collectionOrNull = Expression.Convert(selectCall, typeof(IEnumerable));
        var emptyFallback = Expression.Constant(Array.Empty<object>(), typeof(IEnumerable));
        var collectionSource = Expression.Lambda(Expression.Coalesce(collectionOrNull, emptyFallback), dataParam);
        var collectionTarget = (Expression<Func<Foreach, IEnumerable>>)(x => x.Collection);
        container.Inputs.Add(new MemberMapParameter(collectionSource, collectionTarget));

        StepInputs.AddConstantObjectInput(container, typeof(Foreach), nameof(Foreach.RunParallel), stepDefinition.RunParallel);

        var body = stepDefinition.Do!;
        container.Children.Add(idsByStringId[body[0].Id]);

        // Post-loop continuation (leaf shape): null-matching ValueOutcome -> `next`, if any.
        if (!string.IsNullOrEmpty(stepDefinition.Next))
        {
            if (!idsByStringId.TryGetValue(stepDefinition.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' declares next " +
                    $"'{stepDefinition.Next}', which does not match any step id in this workflow.");
            }

            container.Outcomes.Add(new ValueOutcome
            {
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = stepDefinition.Next,
            });
        }

        definition.Steps.Add(container);

        // Body steps: normal SchemaSteps, item-bound and side-effect-only, chained by their own `next`.
        foreach (var bodyDef in body)
        {
            var bodyType = stepTypes.Resolve(bodyDef.StepType);
            var bodyStep = SchemaStepBuilder.BuildStep(
                bodyType, idsByStringId[bodyDef.Id], bodyDef, resolvedBinder, idsByStringId,
                workflowId, workflowVersion, stepErrorPolicyStore, schemaProvider, serviceProviderIsService, pendingGuards);

            StepInputs.AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.BindsFromItem), true);
            StepInputs.AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);

            definition.Steps.Add(bodyStep);
        }
    }

    /// <summary>
    /// Structural, schema-independent validation for the <c>foreach</c> shape -- symmetric to
    /// <see cref="SchemaStepBuilder.ValidateRoutingShape"/>'s leaf/branch checks, but for the container shape: the
    /// literal <c>stepType</c> marker, foreach-is-a-container-not-a-branch-point, non-empty
    /// <c>foreach</c>/<c>do</c>, and leaf-only/side-effect-only body steps (no nested foreach, no
    /// <c>outcomes</c>/<c>outcomeFrom</c>, no <c>outputPath</c>).
    /// </summary>
    private static void ValidateForeachShape(StepDefinition stepDefinition, string workflowId)
    {
        if (!string.Equals(stepDefinition.StepType, "foreach", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' declares stepType " +
                $"'{stepDefinition.StepType}' -- a foreach container's stepType must be the literal " +
                "'foreach' (it is a marker, never resolved to a step class).");
        }

        if (stepDefinition.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(stepDefinition.OutcomeFrom))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares 'foreach' and also " +
                "'outcomes'/'outcomeFrom' -- a foreach is a container, not a branch point.");
        }

        if (string.IsNullOrWhiteSpace(stepDefinition.Foreach))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' has an empty 'foreach' " +
                "expression -- it must name the collection to iterate.");
        }

        if (stepDefinition.Do is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' has an empty 'do' body -- " +
                "a foreach must declare at least one body step.");
        }

        foreach (var bodyDef in stepDefinition.Do)
        {
            if (bodyDef.Foreach is not null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares its own 'foreach' " +
                    "-- nested foreach is not supported in v1 (leaf-only bodies).");
            }

            if (bodyDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(bodyDef.OutcomeFrom))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares 'outcomes'/" +
                    "'outcomeFrom' -- v1 loop bodies are leaf-only (no branching inside a loop).");
            }

            if (!string.IsNullOrEmpty(bodyDef.OutputPath))
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares 'outputPath' -- v1 " +
                    "loop bodies are side-effect-only and must not write output back into the document. " +
                    "('outputPath' on a body step is reserved for a future per-item write-back feature.)");
            }
        }
    }
}
