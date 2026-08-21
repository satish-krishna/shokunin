using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Statecharts.Durable;

/// <summary>
/// The programmatic seam (ADR-0015, Plan 2 Task 6) that turns an inbound event into one durable
/// <see cref="TransitionWorkflow"/> instance -- the seam Plan 4's HTTP intake will sit behind, and
/// the single home for the epoch gate that protects a late-arriving, armed timeout event (Task 7's
/// escalation timer) from racing an entity that already moved on. Activity launchers and the
/// escalation timer both publish their outcomes back through <see cref="Dispatch"/>, chaining the
/// statechart's full lifecycle one transition at a time: an activity's COMPLETION is the next event.
/// </summary>
public interface IStatechartDispatcher
{
    /// <summary>
    /// Seeds a new entity at the statechart's initial state and returns its id. Mirrors
    /// <see cref="StatechartRuntime.Create"/>'s semantics durably: validates <paramref name="data"/>
    /// against the definition's <c>dataSchema</c>, computes the initial <see cref="EntityStatus"/>
    /// from the initial <see cref="Shokunin.Statecharts.Definition.StateDefinition"/>, and performs
    /// the single creating write through a fresh DI scope.
    /// </summary>
    Task<string> Create(string id, JObject data);

    /// <summary>
    /// Applies one event to <paramref name="entityId"/> by starting a single
    /// <see cref="TransitionWorkflow"/> instance. If <paramref name="evt"/> carries a
    /// <see cref="StateEvent.ArmedSeq"/>, the event is DROPPED -- no transition workflow started, no
    /// state change, no log entry -- when the entity's current <c>Seq</c> (loaded through a fresh DI
    /// scope) no longer matches it. This is the epoch gate's single home: <c>ApplyTransitionStep</c>
    /// does NOT re-check <see cref="StateEvent.ArmedSeq"/>; its own <c>seq</c> fence on the single
    /// write is only the concurrency backstop. A normal event (no <see cref="StateEvent.ArmedSeq"/>)
    /// is never epoch-gated.
    /// </summary>
    Task Dispatch(string entityId, StateEvent evt);
}
