using System.Collections.Generic;

namespace Shokunin.Statecharts.Definition;

public sealed class StateDefinition
{
    public string? Activity { get; set; }
    public IReadOnlyDictionary<string, IReadOnlyList<TransitionDefinition>> On { get; set; }
        = new Dictionary<string, IReadOnlyList<TransitionDefinition>>();
    public bool Terminal { get; set; }

    /// <summary>ADR-0019: a state may race a decision against a durable escalation timer. Additive
    /// -- absent (null) for every state that does not opt in; Plan 1's in-memory runtime never reads
    /// it. See <see cref="DeadlineDefinition"/>.</summary>
    public DeadlineDefinition? Deadline { get; set; }
}
