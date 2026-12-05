using System;
using System.Text.Json.Nodes;

namespace Shokunin.Statecharts.Runtime;

public sealed class EntityInstance
{
    /// <summary>
    /// The single source of an unmistakable <see cref="DefinitionId"/> sentinel for a call site that
    /// has no catalog to pin against yet. Deliberately NOT a plausible-looking id (e.g. reusing
    /// <c>EntityType</c>): a real catalog could very plausibly mint a <see cref="DefinitionId"/> equal
    /// to an entity type string, at which point a plausible-looking placeholder would silently look
    /// like real data instead of failing loudly. The "UNPINNED:" prefix can never be produced by a
    /// real catalog id and is greppable across the repo to find every unpinned entity. Defined once
    /// here rather than hand-written at its call site, so that a second unpinned call site cannot
    /// spell it differently. There is exactly ONE today: the in-memory
    /// <see cref="StatechartRuntime"/>, which has no catalog to pin against. The durable dispatcher
    /// used to be the second and no longer is -- it takes the real pin.
    /// </summary>
    /// <remarks>
    /// The version an unpinned entity carries stays a bare <c>1</c> literal at that call site, and is
    /// deliberately NOT brought under this helper. The helper exists because a plausible-looking
    /// definition id would be indistinguishable from real data; a version number has no such failure
    /// mode -- an entity whose id already screams UNPINNED cannot be misread whatever its version says,
    /// so wrapping the literal would buy symmetry and nothing else.
    /// </remarks>
    public static string UnpinnedDefinitionId(string entityType) => "UNPINNED:" + entityType;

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

    /// <summary>When this entity was created, in UTC. Set once at creation and never rewritten.
    /// DateTime rather than DateTimeOffset, matching the UTC-DateTime convention the rest of this
    /// codebase uses (CommandRecord, DefinitionRecord); the sibling ClosedAt is DateTimeOffset? and
    /// is the known odd one out, deliberately left alone by the slice that added this member.
    /// Required rather than defaulted to DateTime.UtcNow: a default would let a provider adapter
    /// silently forget to map the stored value and return "now" instead of the truth, where required
    /// makes that omission a compile error in ToInstance.</summary>
    public required DateTime CreatedUtc { get; init; }

    /// <summary>Optional parent entity id forming a tree hierarchy. Set once at creation and never
    /// rewritten so a transition cannot create cycles or silently reparent an entity.</summary>
    public string? ParentId { get; init; }

    public required string State { get; set; }
    public EntityStatus Status { get; set; }
    public JsonObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}
