using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;

namespace Switchyard.Workflows.Loading.Shapes;

/// <summary>
/// The plain (non-foreach) leaf/branch shape -- a thin adapter over <see cref="SchemaStepBuilder"/>,
/// mirroring exactly what <see cref="SwitchyardDefinitionLoader.Load"/>'s non-foreach branch did
/// before the strategy dispatch was introduced. The always-true fallback: the loader lists
/// <see cref="ForeachStrategy"/> first, so a foreach step never reaches here.
/// </summary>
internal sealed class SchemaStepStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => true;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => Enumerable.Empty<StepDefinition>();

    public void ValidateDefinition(LoadContext ctx)
    {
        // Leaf/branch validation is build-time, inside Build (SchemaStepBuilder.BuildStep).
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        var built = SchemaStepBuilder.BuildStep(
            stepTypes.Resolve(step.StepType), ctx.IdsByStringId[step.Id], step, ctx.Binder, ctx.IdsByStringId,
            ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);
        ctx.Definition.Steps.Add(built);
    }
}
