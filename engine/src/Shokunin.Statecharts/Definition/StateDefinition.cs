using System.Collections.Generic;
using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class StateDefinition
{
    [JsonProperty("activity")] public string? Activity { get; set; }
    [JsonProperty("on")] public IReadOnlyDictionary<string, IReadOnlyList<TransitionDefinition>> On { get; set; }
        = new Dictionary<string, IReadOnlyList<TransitionDefinition>>();
    [JsonProperty("terminal")] public bool Terminal { get; set; }

    /// <summary>ADR-0019: a state may race a decision against a durable escalation timer. Additive
    /// -- absent (null) for every state that does not opt in; Plan 1's in-memory runtime never reads
    /// it. See <see cref="DeadlineDefinition"/>.</summary>
    [JsonProperty("deadline")] public DeadlineDefinition? Deadline { get; set; }
}
