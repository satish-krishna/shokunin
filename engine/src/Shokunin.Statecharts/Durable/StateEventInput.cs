using Newtonsoft.Json.Linq;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The <see cref="TransitionWorkflow"/> instance's <c>Data</c> shape (ADR-0015): the one event to
/// apply to one entity. Seeded by the caller (Task 6's dispatcher, or a test calling
/// <c>host.StartWorkflow</c> directly) with <see cref="EntityId"/>/<see cref="Type"/> and
/// optionally <see cref="Payload"/>/<see cref="By"/>; <see cref="ArmedSeq"/> starts unset and is
/// written by <see cref="ApplyTransitionStep"/> for <see cref="EnterStateStep"/> to read -- the
/// hand-off between the two composed steps (ADR-0014 split-step).
/// </summary>
public sealed class StateEventInput
{
    /// <summary>The entity this transition applies to.</summary>
    public string EntityId { get; set; } = default!;

    /// <summary>The statechart event type (e.g. <c>"prd.approved"</c>).</summary>
    public string Type { get; set; } = default!;

    /// <summary>Optional data merged into the entity's <c>Data</c> before the guarded transition resolves.</summary>
    public JObject? Payload { get; set; }

    /// <summary>Optional actor/principal that raised the event (logged on the <c>TransitionRecord</c>).</summary>
    public string? By { get; set; }

    /// <summary>
    /// Written by <see cref="ApplyTransitionStep"/>, read by <see cref="EnterStateStep"/>: the
    /// entity's new <c>Seq</c> after the single fenced write -- the POST-WRITE seq, i.e. the entry
    /// epoch <see cref="EnterStateStep"/> stamps onto an armed escalation timer's payload (Task 7).
    /// Left <c>null</c> when <c>TransitionResolver.Resolve</c> found no matching transition
    /// (unhandled event, no write) -- <see cref="EnterStateStep"/> treats a null
    /// <see cref="PostWriteSeq"/> as "nothing to enter" and no-ops.
    /// </summary>
    /// <remarks>
    /// Named <c>PostWriteSeq</c>, NOT <c>ArmedSeq</c>, to avoid colliding in name (not meaning) with
    /// <see cref="Shokunin.Statecharts.Runtime.StateEvent.ArmedSeq"/> -- that field is the INBOUND
    /// epoch-gate check on a timeout event (Task 6's dispatcher), the opposite direction of this
    /// apply-&gt;enter hand-off. A Task 6 review caught the two same-named-different-meaning fields as
    /// a trap; this one was renamed, <c>StateEvent.ArmedSeq</c> was left as-is.
    /// </remarks>
    public long? PostWriteSeq { get; set; }
}
