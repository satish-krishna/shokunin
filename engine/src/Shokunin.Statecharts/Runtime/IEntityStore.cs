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

    IReadOnlyList<TransitionRecord> Log(string id);
}
