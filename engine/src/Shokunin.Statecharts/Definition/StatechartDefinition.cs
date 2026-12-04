using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Shokunin.Statecharts.Definition;

public sealed class StatechartDefinition
{
    [JsonRequired] public string EntityType { get; set; } = default!;
    [JsonRequired] public int Version { get; set; }
    public StatechartMetadata? Metadata { get; set; }
    public JsonObject? DataSchema { get; set; }
    [JsonRequired] public string Initial { get; set; } = default!;
    [JsonRequired] public IReadOnlyDictionary<string, StateDefinition> States { get; set; }
        = new Dictionary<string, StateDefinition>();
}

/// <summary>Optional descriptive metadata carried on a statechart definition for builder UIs.</summary>
public sealed class StatechartMetadata
{
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public string? Category { get; set; }
    public List<string>? Tags { get; set; }
}
