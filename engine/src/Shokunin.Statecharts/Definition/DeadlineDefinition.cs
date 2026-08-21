using Newtonsoft.Json;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// ADR-0019's `deadline: { after, emit }` shape: a state that declares this races the decision
/// against a durable timer. <see cref="After"/> is an ISO-8601 duration (e.g. <c>"PT2H"</c>) or a
/// .NET <see cref="System.TimeSpan"/> string (e.g. <c>"00:00:02"</c>), parsed at escalation-timer
/// runtime (Task 7's <c>EscalationTimerWorkflow</c>), not at load time -- the loader stays agnostic
/// of the durable side entirely (Plan 1's in-memory <see cref="Shokunin.Statecharts.Runtime.StatechartRuntime"/>
/// never reads this field). <see cref="Emit"/> is the statechart event name the timer publishes on
/// expiry (e.g. <c>"deploy.timed-out"</c>) -- an ordinary event the target state must handle in its
/// own <c>on</c> map, exactly like any other event.
/// </summary>
public sealed class DeadlineDefinition
{
    [JsonProperty("after", Required = Required.Always)]
    public string After { get; set; } = default!;

    [JsonProperty("emit", Required = Required.Always)]
    public string Emit { get; set; } = default!;
}
