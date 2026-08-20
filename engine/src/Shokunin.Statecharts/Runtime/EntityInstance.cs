using System;
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed class EntityInstance
{
    public required string Id { get; init; }
    public required string EntityType { get; init; }
    public required string State { get; set; }
    public EntityStatus Status { get; set; }
    public JObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}
