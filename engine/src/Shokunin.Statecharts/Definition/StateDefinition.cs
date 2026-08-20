using System.Collections.Generic;
using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class StateDefinition
{
    [JsonProperty("activity")] public string? Activity { get; set; }
    [JsonProperty("on")] public IReadOnlyDictionary<string, IReadOnlyList<TransitionDefinition>> On { get; set; }
        = new Dictionary<string, IReadOnlyList<TransitionDefinition>>();
    [JsonProperty("terminal")] public bool Terminal { get; set; }
}
