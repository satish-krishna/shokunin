using System.Collections.Generic;

namespace Shokunin.Statecharts.Runtime;

// Runs a state's activity and returns the outcome event(s) it emits. Synchronous in Plan 1
// (a scripted fake in tests); Plans 2 and 4 make this durable/async via workflow-core.
public interface IActivityInvoker
{
    IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity);
}
