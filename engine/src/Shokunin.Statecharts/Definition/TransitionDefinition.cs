using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

public sealed class TransitionDefinition
{
    [JsonProperty("when")] public string? When { get; set; }
    [JsonProperty("to", Required = Required.Always)] public string To { get; set; } = default!;
}
