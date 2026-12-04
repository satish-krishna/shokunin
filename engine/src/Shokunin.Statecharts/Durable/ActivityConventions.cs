using System;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The activity-spine's shared naming contract (activity-spine slice A, Task 3): every activity
/// workflow instance <see cref="WorkflowActivityLauncher"/> starts is stamped with a
/// <c>WorkflowInstance.Reference</c> built by <see cref="BuildReference"/>, and the later
/// subscriber/sweep (Tasks 5-6) parses it back with <see cref="TryParseReference"/> to recover which
/// entity and which launch epoch the completed activity belongs to -- exactly the same
/// reference-round-trips-through-persistence pattern <c>EnterStateStep</c>'s escalation pair already
/// proves via <c>correlationKey</c> (see <c>TerminateByReferenceSpikeTests</c>).
/// </summary>
public static class ActivityConventions
{
    /// <summary>Prefix marking a <c>WorkflowInstance.Reference</c> as an activity-spine reference,
    /// distinguishing it from the escalation timer/bridge pair's own reference convention.</summary>
    public const string ReferencePrefix = "activity:";

    /// <summary>Reserved event name for an activity that failed; Task 4 gives it terminal meaning
    /// (routing the entity to a failure transition). Not yet published by anything in this task.</summary>
    public const string FailedEvent = "activity.failed";

    /// <summary>Reserved event name for an activity that completed with no explicit <c>event</c> in
    /// its terminal data. <see cref="ApplyTransitionStep"/> validates and merges any accompanying
    /// <c>payload</c> into entity data and settles the entity in its current state.</summary>
    public const string SettledEvent = "activity.settled";

    /// <summary>The namespace reserved for the activity spine's own events. HTTP intake rejects any
    /// event type starting with this, because a caller able to post one could complete an activity
    /// that never ran or forge the terminal failure mark. Matched as a PREFIX rather than against a
    /// list of known names, so a reserved event added later is covered without a second edit.</summary>
    public const string ReservedEventPrefix = "activity.";

    /// <summary>Builds the reference stamped on an activity's <c>WorkflowInstance</c>: the entity id and
    /// the launch epoch (the entity's <c>Seq</c> at launch time), joined so
    /// <see cref="TryParseReference"/> can recover both later.</summary>
    public static string BuildReference(string entityId, long launchEpoch) =>
        $"{ReferencePrefix}{entityId}:{launchEpoch}";

    /// <summary>Parses a reference built by <see cref="BuildReference"/> back into its entity id and
    /// launch epoch. Uses <c>LastIndexOf(':')</c> -- not the first -- so an <paramref name="reference"/>
    /// whose entity id itself contains ':' still parses correctly, since the epoch is always the
    /// final ':'-delimited segment.</summary>
    public static bool TryParseReference(string? reference, out string entityId, out long launchEpoch)
    {
        entityId = "";
        launchEpoch = 0;
        if (reference is null || !reference.StartsWith(ReferencePrefix, StringComparison.Ordinal))
            return false;

        var rest = reference[ReferencePrefix.Length..];
        var i = rest.LastIndexOf(':');
        if (i <= 0)
            return false;

        entityId = rest[..i];
        return long.TryParse(rest[(i + 1)..], out launchEpoch);
    }
}
