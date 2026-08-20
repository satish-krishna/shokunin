using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

namespace Shokunin.Modules.Workflows.Infrastructure.Triage;

/// <summary>DI-constructed: injects the durable decision store and records a "would-remediate"
/// <see cref="TriageDecision"/> for the default (non-"high") branch. Binds the same
/// <see cref="TriageVerdictIn"/> shape as <see cref="RecordEscalationStep"/> -- both record steps
/// share the input DTO, differing only in the fixed <c>Decision</c> label they write. Slice-1 is
/// read-only -- "record, don't act" -- so this step performs no side effect on the world beyond
/// the recorded decision itself. Output is <see cref="Unit"/> -- a side-effect-only leaf, no
/// write-back to Data.</summary>
public sealed class RecordRemediationStep : SchemaStep<TriageVerdictIn, Unit>
{
    private readonly ITriageDecisionStore _store;

    public RecordRemediationStep(ITriageDecisionStore store)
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
                Decision = "would-remediate",
                CreatedUtc = DateTime.UtcNow,
            },
            CancellationToken.None);
        return Unit.Value;
    }
}
