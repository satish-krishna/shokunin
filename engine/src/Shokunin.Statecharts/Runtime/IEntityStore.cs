using System.Collections.Generic;

namespace Shokunin.Statecharts.Runtime;

public interface IEntityStore
{
    EntityInstance? Load(string id);
    void Create(EntityInstance entity);
    void Save(EntityInstance entity);                 // requires entity.Seq == stored.Seq; the STORE advances to Seq+1 -- entity.Seq is left untouched by the call
    void AppendLog(TransitionRecord record);

    /// <summary>
    /// Writes <paramref name="entity"/> (same <c>seq</c>-fenced, non-mutating contract as
    /// <see cref="Save"/>) AND appends <paramref name="record"/> to the transition log as ONE atomic
    /// commit -- a crash between the two is structurally impossible, because there is no "between":
    /// either both land or neither does. A stale <c>entity.Seq</c> throws <see cref="ConcurrencyException"/>
    /// and writes NEITHER the entity nor the log record (all-or-nothing, mirroring <see cref="Save"/>'s
    /// stale-seq contract). Every caller that writes an entity AND logs the transition in the same
    /// operation (<c>ApplyTransitionStep</c>, <c>StatechartRuntime.Drain</c>) MUST use this instead of
    /// calling <see cref="Save"/> then <see cref="AppendLog"/> as two separate commits.
    /// </summary>
    void SaveWithLog(EntityInstance entity, TransitionRecord record);

    /// <summary>
    /// Clears <see cref="EntityInstance.PendingEnterSeq"/> and <see cref="EntityInstance.PendingEnterSince"/>
    /// if and only if the stored mark equals <paramref name="seq"/>, and does NOT advance the entity's
    /// <c>seq</c>. A no-op when the mark is absent or belongs to a different transition (ADR-0035).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The non-advance is a correctness requirement, not an optimization</b>, which is why this is a
    /// method on the port rather than a <see cref="Save"/> with two fields nulled. Every other write
    /// path here advances <c>seq</c> — <see cref="Save"/> and <see cref="SaveWithLog"/> both do, on
    /// every provider. Clearing the mark through one of those would advance <c>seq</c> a SECOND time
    /// for a single transition, which makes the entity look as though it transitioned again, feeds a
    /// bogus <c>seq</c> to the epoch gate on every later event, and invalidates the escalation timer
    /// that <c>EnterStateStep</c> just armed — that timer carries <c>armedSeq = postWriteSeq</c> and
    /// would be gated out as stale the instant it fired.
    /// </para>
    /// <para>
    /// Conditional on <paramref name="seq"/> rather than unconditional so that a clear cannot erase a
    /// mark belonging to a transition that overtook this one, and so that calling it twice is safe.
    /// </para>
    /// </remarks>
    void ClearPendingEnter(string id, long seq);

    IReadOnlyList<TransitionRecord> Log(string id);
}
