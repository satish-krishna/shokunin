using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartDefinition
{
    [JsonProperty("entityType", Required = Required.Always)] public string EntityType { get; set; } = default!;
    [JsonProperty("version", Required = Required.Always)] public int Version { get; set; }
    [JsonProperty("dataSchema")] public JObject? DataSchema { get; set; }
    [JsonProperty("initial", Required = Required.Always)] public string Initial { get; set; } = default!;
    [JsonProperty("states", Required = Required.Always)] public IReadOnlyDictionary<string, StateDefinition> States { get; set; }
        = new Dictionary<string, StateDefinition>();
}
