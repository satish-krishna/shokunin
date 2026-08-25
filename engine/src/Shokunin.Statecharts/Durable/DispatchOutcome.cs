namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The verdict of one <see cref="IStatechartDispatcher.Dispatch"/> call. This is ADR-0024's outcome
/// vocabulary as a RETURN VALUE rather than only an Activity tag: HTTP command intake has to record
/// what happened to an event, and a span tag is not readable by the caller that produced it.
/// </summary>
/// <remarks>
/// The members are named against StatechartDiagnostics.Outcomes' frozen strings, and
/// <see cref="TagFor"/> is the single mapping between them, so the tag and the return value cannot
/// drift apart by copy-paste -- the same argument ADR-0024 makes for freezing the tag keys in one
/// place. <see cref="Failed"/> has no tag of its own: the activity-failed mark is a committed,
/// seq-fenced write, so it reports the transitioned tag while remaining distinguishable to a caller.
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
}
