using System.Threading.Tasks;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The durable activity seam (ADR-0015): launches the target state's activity for
/// <paramref name="entity"/> as a durable, asynchronous side effect -- unlike Plan 1's
/// <see cref="IActivityInvoker"/>, which runs an activity synchronously in-process and returns its
/// outcome event(s) directly. A real launcher (Plan 4) starts the activity's own durable workflow
/// (e.g. via <c>IWorkflowHost.StartWorkflow</c>) and lets its eventual completion feed back into the
/// statechart via a separate event, not a return value here. Tests use a scripted double that
/// publishes a scripted outcome event instead of driving a real activity.
/// </summary>
public interface IActivityLauncher
{
    /// <summary>Launches <paramref name="activityId"/> for <paramref name="entity"/>. Fire-and-forget from
    /// <see cref="EnterStateStep"/>'s point of view -- the activity's outcome arrives later, as its own event.</summary>
    Task Launch(string activityId, EntityInstance entity);
}
