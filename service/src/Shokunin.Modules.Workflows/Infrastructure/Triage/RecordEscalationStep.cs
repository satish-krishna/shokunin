using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Infrastructure.Kata;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows.Infrastructure.Triage;

/// <summary>The nested verdict DTO both record steps bind, from <c>$.outcome.verdict</c> --
/// <see cref="KataOutcome"/> hand-builds that JObject with literal camelCase keys ("severity",
/// "recommendedAction"), and Newtonsoft's default deserializer matches JSON property names to CLR
/// property names case-insensitively (the same convention <c>KataLaunchStep</c>'s <c>KataLaunchIn</c>
/// relies on for reading, distinct from the WRITE side which needs an explicit
/// <c>[JsonProperty]</c> -- see that type's remarks), so no attribute is needed here.</summary>
public sealed class TriageVerdict
{
    public string Severity { get; set; } = "";
    public string RecommendedAction { get; set; } = "";
}

/// <summary>The input DTO both record steps bind from the workflow document at their
/// <c>inputPath</c> (<c>$.outcome</c> -- the <c>waitFor</c> step's landed payload, shaped
/// <c>{ exit, verdict: { severity, recommendedAction } }</c>). <see cref="Verdict"/> nests the
/// fields this step actually reads.</summary>
public sealed class TriageVerdictIn
{
    public TriageVerdict? Verdict { get; set; }
}

/// <summary>DI-constructed: injects the durable decision store and records a "would-escalate"
/// <see cref="TriageDecision"/> for the "high"-severity branch. Slice-1 is read-only -- "record,
/// don't act" -- so this step performs no side effect on the world beyond the recorded decision
/// itself. Output is <see cref="Unit"/> -- a side-effect-only leaf, no write-back to Data.</summary>
public sealed class RecordEscalationStep : SchemaStep<TriageVerdictIn, Unit>
{
    private readonly ITriageDecisionStore _store;

    public RecordEscalationStep(ITriageDecisionStore store)
    {
        _store = store;
    }

    protected override async Task<Unit> Execute(TriageVerdictIn input, IStepExecutionContext ctx)
    {
        await _store.Save(
            new TriageDecision
            {
                Id = Guid.NewGuid().ToString(),
                Severity = input.Verdict?.Severity ?? "",
                RecommendedAction = input.Verdict?.RecommendedAction ?? "",
                Decision = "would-escalate",
                CreatedUtc = DateTime.UtcNow,
            },
            CancellationToken.None);
        return Unit.Value;
    }
}
