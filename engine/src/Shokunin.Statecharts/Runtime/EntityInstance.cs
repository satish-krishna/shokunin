using System;
using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Runtime;

public sealed class EntityInstance
{
    public required string Id { get; init; }
    public required string EntityType { get; init; }

    /// <summary>The catalog definition id this entity was created against. Set once at creation and
    /// never rewritten: an entity keeps running the definition text it started on for its whole life,
    /// regardless of a later publish against the same id (ADR-0031).</summary>
    public required string DefinitionId { get; init; }

    /// <summary>The CATALOG-assigned version of <see cref="DefinitionId"/> this entity is pinned to.
    /// Distinct from the statechart document's own internal "version" field, which the catalog does
    /// not read and which this member never holds.</summary>
    public required int DefinitionVersion { get; init; }

    public required string State { get; set; }
    public EntityStatus Status { get; set; }
    public JObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}
