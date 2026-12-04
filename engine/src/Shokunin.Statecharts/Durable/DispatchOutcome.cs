namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The verdict of one <see cref="IStatechartDispatcher.Dispatch"/> call. This is ADR-0024's outcome
/// vocabulary as a RETURN VALUE rather than only an Activity tag: HTTP command intake has to record
/// what happened to an event, and a span tag is not readable by the caller that produced it.
/// </summary>
/// <remarks>
/// The members are named against StatechartDiagnostics.Outcomes' frozen strings, and both the span
/// tag and this returned value are set at the same branch points in ApplyTransitionStep and
/// StatechartDispatcher -- not derived one from the other. <see cref="Failed"/> has no tag of its
/// own: the activity-failed mark is a committed, seq-fenced write, so it reports the transitioned
/// tag while remaining distinguishable to a caller through this return value.
/// </remarks>
public enum DispatchOutcome
{
    /// <summary>A guarded transition resolved and its seq-fenced write committed.</summary>
    Transitioned,

    /// <summary>No transition matched the event in the entity's current state. No write occurred.</summary>
    DroppedUnhandled,

    /// <summary>The epoch gate dropped an armed event because the entity had already moved on.</summary>
    DroppedStale,

    /// <summary>An activity-failed event with no domain transition marked the entity Failed.</summary>
    Failed,

    /// <summary>A step failed and the transition instance terminated. The entity was not advanced.</summary>
    Error,

    /// <summary>
    /// No transition matched the event while the entity was <see cref="Runtime.EntityStatus.InProgress"/>
    /// (an activity is currently in flight). No write occurred; command intake holds the command as
    /// pending and replays it once the entity settles.
    /// </summary>
    Deferred,
}
