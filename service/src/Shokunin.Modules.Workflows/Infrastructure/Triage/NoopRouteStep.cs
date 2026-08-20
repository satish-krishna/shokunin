using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows.Infrastructure.Triage;

/// <summary>Passthrough branch-point step: exists ONLY to be the loader's branch point via its
/// loader-wired <c>OutcomeFrom</c> (<c>triage-workflow.json</c>'s "route" step sets it to
/// <c>$.outcome.verdict.severity</c>, so the loader wires the "high"/default outcomes onto this
/// step's <c>WorkflowStep</c> per <c>SchemaStepBuilder.BuildBranchOutcomes</c> -- ADR-0007).
/// Writes nothing meaningful: <see cref="Unit"/> is an empty record, so the default
/// <c>SchemaStepOutputMode.Document</c> root-merge is a harmless no-op. Mirrors
/// <c>LoaderBranchingTests.DecideBranchStep</c>'s pattern (plain-string outcome routing, no enum
/// involved -- this step declares no <c>outputPath</c>, so <c>outcomeFrom</c> falls entirely
/// outside this step's own output schema region, and <c>ValidateEnumExhaustiveness</c> correctly
/// skips exhaustiveness checking rather than rejecting the free-string branch).</summary>
public sealed class NoopRouteStep : SchemaStep<JObject, Unit>
{
    protected override Task<Unit> Execute(JObject input, IStepExecutionContext ctx)
    {
        return Task.FromResult(Unit.Value);
    }
}
