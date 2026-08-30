using System;
using Newtonsoft.Json.Linq;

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

    public required string State { get; set; }
    public EntityStatus Status { get; set; }
    public JObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>
    /// The <c>seq</c> of a transition whose state advance committed but whose entry (activity launch
    /// and escalation arming) has not been confirmed. Null means no transition is outstanding
    /// (ADR-0035).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Written by <c>ApplyTransitionStep</c> inside the same seq-fenced write that advances the state,
    /// and cleared by <c>EnterStateStep</c> via <see cref="IEntityStore.ClearPendingEnter"/> once the
    /// entry succeeded. The placement is the point: a policy of recording the failure when it happens
    /// cannot fire on a crash, because nothing is alive to write the record. A mark written BEFORE the
    /// side-effecting half is present precisely when nobody was there to report anything.
    /// </para>
    /// <para>
    /// A seq rather than a boolean so it names WHICH transition is outstanding, which is what makes the
    /// clear conditional and therefore safe against a transition that overtook it.
    /// </para>
    /// </remarks>
    public long? PendingEnterSeq { get; set; }

    /// <summary>
    /// When <see cref="PendingEnterSeq"/> was written. Set and cleared with it, never independently.
    /// </summary>
    /// <remarks>
    /// The mark is legitimately present on a HEALTHY in-flight transition, for the window between the
    /// state advance and the entry. Without this timestamp an operator query would report every
    /// in-flight transition as broken -- useless in exact proportion to how busy the system is. The
    /// query is `PendingEnterSeq IS NOT NULL AND PendingEnterSince &lt; now - threshold`, and both
    /// members living on the row is what keeps that an indexed scan rather than a join (ADR-0035).
    /// </remarks>
    public DateTimeOffset? PendingEnterSince { get; set; }
}
