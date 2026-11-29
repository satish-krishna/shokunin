using System.Text.Json.Nodes;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// One inbound statechart event. <see cref="ArmedSeq"/> is optional and is only meaningful to the
/// durable dispatcher's epoch gate (<c>Shokunin.Statecharts.Durable.StatechartDispatcher.Dispatch</c>,
/// Plan 2 Task 6): a timeout event armed by the escalation timer (Task 7) against a specific entity
/// <c>Seq</c> carries that seq here, and the dispatcher drops the event if the entity has since moved
/// past it. A normal event leaves <see cref="ArmedSeq"/> <c>null</c> and is never epoch-gated.
/// <see cref="Shokunin.Statecharts.Runtime.StatechartRuntime"/> (Plan 1, in-memory) does not read
/// this field at all -- it has no epoch gate.
/// </summary>
public sealed record StateEvent(string Type, JsonObject? Payload = null, string? By = null, long? ArmedSeq = null);
