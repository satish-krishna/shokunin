using System;

namespace Shokunin.Modules.Workflows.Domain;

/// <summary>The triage decision recorded during slice-1 orchestration — separate from workflow state,
/// which is the point: "record a decision" means a real decision record in the outside world.</summary>
public sealed class TriageDecision
{
    public string Id { get; set; } = "";
    public string Severity { get; set; } = "";
    public string RecommendedAction { get; set; } = "";
    public string Decision { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}
