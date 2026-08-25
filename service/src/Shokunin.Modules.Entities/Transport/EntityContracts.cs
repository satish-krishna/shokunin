using System;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Transport;

public sealed class CreateEntityRequest
{
    public string Id { get; set; } = "";
    public string DefinitionId { get; set; } = "";

    /// <summary>Omit to pin the latest ACTIVE version. Supplied, it pins that exact version, which is
    /// readable even when deprecated.</summary>
    public int? Version { get; set; }

    public JsonElement Data { get; set; }
}

public sealed class EntityResponse
{
    public string Id { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public int DefinitionVersion { get; set; }
    public string State { get; set; } = "";
    public string Status { get; set; } = "";
    public long Seq { get; set; }
    public JsonElement? Data { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public static EntityResponse From(EntityInstance e) => new()
    {
        Id = e.Id,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status.ToString(),
        Seq = e.Seq,
        Data = ToJsonElement(e.Data),
        ClosedAt = e.ClosedAt,
    };

    // Bridged once, at the boundary, the same way GetInstanceStatusEndpoint.ToJsonElement does.
    private static JsonElement? ToJsonElement(JObject? data) =>
        data is null ? null : JsonDocument.Parse(data.ToString()).RootElement.Clone();
}
