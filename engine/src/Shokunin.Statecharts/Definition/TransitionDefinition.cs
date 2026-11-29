using System.Text.Json.Serialization;

namespace Shokunin.Statecharts.Definition;

public sealed class TransitionDefinition
{
    public string? When { get; set; }
    [JsonRequired] public string To { get; set; } = default!;
}
