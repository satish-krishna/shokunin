using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Transport;

public sealed class CreateEntityRequest
{
    public string Id { get; set; } = "";
    public string DefinitionId { get; set; } = "";

    /// <summary>Omit to pin the latest ACTIVE version. Supplied, it pins that exact version, which is
    /// readable even when deprecated.</summary>
    public int? Version { get; set; }

    /// <summary>Optional parent entity id forming a tree hierarchy. Immutable once created.</summary>
    public string? ParentId { get; set; }

    public JsonElement Data { get; set; }
}

public sealed class EntityResponse
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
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
        ParentId = e.ParentId,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status.ToString(),
        Seq = e.Seq,
        Data = ToJsonElement(e.Data),
        ClosedAt = e.ClosedAt,
    };

    private static JsonElement? ToJsonElement(JsonObject? data) =>
        data is null ? null : JsonSerializer.SerializeToElement(data);
}

public sealed class GetEntityRequest
{
    public string Id { get; set; } = "";
}

/// <summary>
/// One row of a listing. Omits <see cref="Data"/> by default so unbounded entity payloads do not
/// dominate list responses; populates <see cref="Data"/> only with the projected fields requested
/// via the <c>fields</c> query parameter.
/// </summary>
public sealed class EntitySummaryResponse
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    public string EntityType { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public int DefinitionVersion { get; set; }
    public string State { get; set; } = "";
    public string Status { get; set; } = "";
    public long Seq { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>
    /// Projected entity data fields when the caller supplies the <c>fields</c> query parameter;
    /// omitted from JSON otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, object?>? Data { get; set; }

    public static EntitySummaryResponse From(EntityInstance e, IReadOnlyList<string>? fields = null) => new()
    {
        Id = e.Id,
        ParentId = e.ParentId,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status.ToString(),
        Seq = e.Seq,
        CreatedUtc = e.CreatedUtc,
        ClosedAt = e.ClosedAt,
        Data = fields is null ? null : EntityLister.ProjectData(e.Data, fields),
    };
}

public sealed class ListEntitiesRequest
{
    public string? Type { get; set; }
    public string? State { get; set; }
    public string? Status { get; set; }
    public string? ParentId { get; set; }
    public bool? RootOnly { get; set; }

    /// <summary>Optional JMESPath predicate evaluated against each entity's <c>data</c> object.</summary>
    public string? Filter { get; set; }

    /// <summary>Optional comma-separated JMESPath expressions projected into each item's <c>data</c> object.</summary>
    public string? Fields { get; set; }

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

public sealed class ChildTypeSummaryResponse
{
    public int Total { get; set; }
    public int Active { get; set; }
    public Dictionary<string, int> ByState { get; set; } = new();
    public Dictionary<string, int> ByStatus { get; set; } = new();

    public static ChildTypeSummaryResponse From(ChildTypeSummary summary) => new()
    {
        Total = summary.Total,
        Active = summary.Active,
        ByState = new Dictionary<string, int>(summary.ByState),
        ByStatus = new Dictionary<string, int>(summary.ByStatus),
    };
}

public sealed class ChildSummaryResponse
{
    public int Total { get; set; }
    public int Active { get; set; }
    public Dictionary<string, int> ByState { get; set; } = new();
    public Dictionary<string, int> ByStatus { get; set; } = new();
    public Dictionary<string, ChildTypeSummaryResponse> ByType { get; set; } = new();

    public static ChildSummaryResponse From(ChildSummary summary)
    {
        var byType = new Dictionary<string, ChildTypeSummaryResponse>(summary.ByType.Count);
        foreach (var (type, entry) in summary.ByType)
        {
            byType[type] = ChildTypeSummaryResponse.From(entry);
        }

        return new ChildSummaryResponse
        {
            Total = summary.Total,
            Active = summary.Active,
            ByState = new Dictionary<string, int>(summary.ByState),
            ByStatus = new Dictionary<string, int>(summary.ByStatus),
            ByType = byType,
        };
    }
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
