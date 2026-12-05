namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Reserved event namespace for parent/child hierarchy propagation. Parallel to
/// <see cref="ActivityConventions"/>: external HTTP command intake rejects events starting with
/// <see cref="ReservedEventPrefix"/> so callers cannot forge child-rollup notifications.
/// </summary>
public static class ChildConventions
{
    /// <summary>Namespace prefix reserved for engine-emitted hierarchy events.</summary>
    public const string ReservedEventPrefix = "child.";

    /// <summary>
    /// Event dispatched to a parent entity whenever one of its direct children is created or
    /// commits a state/status change. Parent transitions evaluate guards against the live
    /// <c>children</c> rollup computed from the store under the parent's per-entity lock.
    /// </summary>
    public const string ChangedEvent = "child.changed";
}
