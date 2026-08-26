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

public sealed class GetEntityRequest
{
    public string Id { get; set; } = "";
}

/// <summary>
/// One row of a listing. Deliberately NOT EntityResponse: it drops Data, which is unbounded and would
/// dominate a page (exactly as DefinitionSummary drops Text), and which is JsonElement? -- the known
/// codegen trap that generates as "void | null" in the TypeScript client. The point read keeps Data
/// and keeps that generated type; a listing has no reason to inherit it.
/// </summary>
public sealed class EntitySummaryResponse
{
    public string Id { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public int DefinitionVersion { get; set; }
    public string State { get; set; } = "";
    public string Status { get; set; } = "";
    public long Seq { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public static EntitySummaryResponse From(EntityInstance e) => new()
    {
        Id = e.Id,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status.ToString(),
        Seq = e.Seq,
        CreatedUtc = e.CreatedUtc,
        ClosedAt = e.ClosedAt,
    };
}

public sealed class ListEntitiesRequest
{
    public string? Type { get; set; }
    public string? State { get; set; }
    public string? Status { get; set; }
    public string? Sort { get; set; }
    public string? Order { get; set; }
    public string? Cursor { get; set; }
    public int? Limit { get; set; }
}

public sealed class ListEntitiesResponse
{
    public EntitySummaryResponse[] Items { get; set; } = [];
    public string? NextCursor { get; set; }
}

public sealed class TransitionResponse
{
    public long Seq { get; set; }
    public string From { get; set; } = "";
    public string Event { get; set; } = "";
    public string? Guard { get; set; }
    public string To { get; set; } = "";
    public string? By { get; set; }
    public DateTimeOffset At { get; set; }

    public static TransitionResponse FromRecord(TransitionRecord r) => new()
    {
        Seq = r.Seq,
        From = r.From,
        Event = r.Event,
        Guard = r.Guard,
        To = r.To,
        By = r.By,
        At = r.At,
    };
}
