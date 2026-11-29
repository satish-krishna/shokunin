using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartDefinition
{
    [JsonRequired] public string EntityType { get; set; } = default!;
    [JsonRequired] public int Version { get; set; }
    public JsonObject? DataSchema { get; set; }
    [JsonRequired] public string Initial { get; set; } = default!;
    [JsonRequired] public IReadOnlyDictionary<string, StateDefinition> States { get; set; }
        = new Dictionary<string, StateDefinition>();
}
