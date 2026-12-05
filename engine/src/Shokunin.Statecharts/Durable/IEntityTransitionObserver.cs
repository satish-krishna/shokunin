using System.Threading.Tasks;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// Optional observer notified off-stack (after the per-entity lock has been released) whenever
/// <see cref="StatechartDispatcher.Dispatch"/> commits a state change (transition, activity
/// settlement, or activity-failure mark). Registered via DI so higher layers (such as deferred
/// command draining in <c>Shokunin.Modules.Entities</c>) can react without introducing a
/// reverse dependency from the engine onto modules.
/// </summary>
public interface IEntityTransitionObserver
{
    Task OnEntityChanged(string entityId, DispatchOutcome outcome);

    /// <summary>
    /// Invoked off-stack after <see cref="StatechartDispatcher.Create"/> persists a new entity so
    /// observers such as <see cref="ParentNotificationCoordinator"/> can react to new children.
    /// </summary>
    Task OnEntityCreated(string entityId) => Task.CompletedTask;
}
