using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Json;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// Serialization envelope stored in <c>&lt;root&gt;/&lt;entityId&gt;.json</c>. Holding the entity
/// snapshot and its append-only transition log in a single JSON file lets
/// <see cref="FileSystemEntityStore.SaveWithLog"/> commit both via one atomic temp-file rename.
/// </summary>
internal sealed class EntityFileEnvelope
{
    public EntityFileRecord? Entity { get; set; }
    public List<TransitionFileRecord> Log { get; set; } = [];
}

internal sealed class EntityFileRecord
{
    public required string Id { get; set; }
    public required string EntityType { get; set; }
    public required string DefinitionId { get; set; }
    public required int DefinitionVersion { get; set; }
    public required DateTime CreatedUtc { get; set; }
    public string? ParentId { get; set; }
    public required string State { get; set; }
    public required EntityStatus Status { get; set; }
    public required JsonObject Data { get; set; }
    public required long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public static EntityFileRecord From(EntityInstance entity, long seq) => new()
    {
        Id = entity.Id,
        EntityType = entity.EntityType,
        DefinitionId = entity.DefinitionId,
        DefinitionVersion = entity.DefinitionVersion,
        CreatedUtc = DateTime.SpecifyKind(entity.CreatedUtc, DateTimeKind.Utc),
        ParentId = entity.ParentId,
        State = entity.State,
        Status = entity.Status,
        Data = entity.Data.DeepClone().AsObject(),
        Seq = seq,
        ClosedAt = entity.ClosedAt,
    };

    public EntityInstance ToInstance() => new()
    {
        Id = Id,
        EntityType = EntityType,
        DefinitionId = DefinitionId,
        DefinitionVersion = DefinitionVersion,
        CreatedUtc = DateTime.SpecifyKind(CreatedUtc, DateTimeKind.Utc),
        ParentId = ParentId,
        State = State,
        Status = Status,
        Data = Data.DeepClone().AsObject(),
        Seq = Seq,
        ClosedAt = ClosedAt,
    };
}

internal sealed class TransitionFileRecord
{
    public required Guid Id { get; set; }
    public required string EntityId { get; set; }
    public required long Seq { get; set; }
    public required string From { get; set; }
    public required string Event { get; set; }
    public string? Guard { get; set; }
    public required string To { get; set; }
    public string? By { get; set; }
    public required DateTimeOffset At { get; set; }

    public static TransitionFileRecord FromDomain(TransitionRecord record) => new()
    {
        Id = record.Id.Value,
        EntityId = record.EntityId,
        Seq = record.Seq,
        From = record.From,
        Event = record.Event,
        Guard = record.Guard,
        To = record.To,
        By = record.By,
        At = record.At,
    };

    public TransitionRecord ToDomain() => new(
        new PseudoKey(Id),
        EntityId,
        Seq,
        From,
        Event,
        Guard,
        To,
        By,
        At);
}

internal static class FileSystemJson
{
    /// <summary>
    /// Pretty-printed <see cref="ShokuninJsonOptions.Default"/> (camelCase properties and strict
    /// camelCase string enums) so entity and metadata files produce clean, readable Git diffs.
    /// </summary>
    public static JsonSerializerOptions Pretty { get; } = CreatePretty();

    private static JsonSerializerOptions CreatePretty()
    {
        var options = new JsonSerializerOptions(ShokuninJsonOptions.Default)
        {
            WriteIndented = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }
}
