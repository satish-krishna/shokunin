using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows.Infrastructure.Triage;

/// <summary>Passthrough branch-point step: exists ONLY to be the loader's branch point via its
/// loader-wired <c>OutcomeFrom</c> (<c>triage-workflow.json</c>'s "route" step sets it to
/// <c>$.outcome.verdict.severity</c>, so the loader wires the "high"/default outcomes onto this
/// step's <c>WorkflowStep</c> per <c>SchemaStepBuilder.BuildBranchOutcomes</c> -- ADR-0007).
/// Writes nothing meaningful: <see cref="Unit"/> is an empty record, so the default
/// <c>SchemaStepOutputMode.Document</c> root-merge is a harmless no-op.</summary>
public sealed class NoopRouteStep : SchemaStep<JsonObject, Unit>
{
    protected override Task<Unit> Execute(JsonObject input, IStepExecutionContext ctx)
    {
        return Task.FromResult(Unit.Value);
    }
}
