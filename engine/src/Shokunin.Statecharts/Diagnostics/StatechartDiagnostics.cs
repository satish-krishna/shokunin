using System.Diagnostics;

namespace Shokunin.Statecharts.Diagnostics;

/// <summary>
/// The single source of statechart telemetry and the frozen vocabulary shared by BOTH traces and
/// logs (ADR: one-trace-per-dispatch, slice-per-trace by correlation). The library emits through the
/// in-box <see cref="System.Diagnostics.ActivitySource"/> ONLY -- never an OpenTelemetry or exporter
/// type -- so a host wires its own tracer provider (<c>AddSource("Shokunin.Statecharts")</c>) and the
/// library stays exporter-agnostic. When no listener is attached, <see cref="ActivitySource.StartActivity"/>
/// returns null and every <c>activity?.SetTag(...)</c> is a cheap no-op.
/// </summary>
/// <remarks>
/// Because the trace model is slice-per-trace (each <c>Dispatch</c> call is its own trace, correlated
/// to the entity only by the <see cref="Tags.EntityId"/> tag -- trace context is NEVER persisted
/// across a park/resume), the identifier tags below are load-bearing: correlation IS the trace. The
/// SAME keys are used as <c>ILogger</c> scope state so traces and logs speak one vocabulary.
/// </remarks>
public static class StatechartDiagnostics
{
    /// <summary>The ActivitySource name a host adds to its tracer provider to collect statechart spans.</summary>
    public const string ActivitySourceName = "Shokunin.Statecharts";

    public static readonly ActivitySource Source = new(
        ActivitySourceName,
        typeof(StatechartDiagnostics).Assembly.GetName().Version?.ToString() ?? "0.0.0");

    /// <summary>
    /// Span operation names. One root span per inbound event (<see cref="Dispatch"/>); the escalation
    /// arm/cancel spans nest UNDER a dispatch span (both run inside a dispatch slice). "Fire" has no
    /// span of its own -- a timer's fire is just another <see cref="Dispatch"/> of the timeout event.
    /// </summary>
    public static class Spans
    {
        public const string Dispatch = "statechart.dispatch";
        public const string EscalationArm = "statechart.escalation.arm";
        public const string EscalationCancel = "statechart.escalation.cancel";
    }

    /// <summary>The frozen tag/scope keys. Shared by spans and log scopes -- do not diverge (ADR).</summary>
    public static class Tags
    {
        public const string EntityType = "statechart.entity_type";
        public const string EntityId = "statechart.entity_id";
        public const string State = "statechart.state";
        public const string FromState = "statechart.from_state";
        public const string ToState = "statechart.to_state";
        public const string EventType = "statechart.event_type";
        public const string EventBy = "statechart.event_by";
        public const string Guard = "statechart.guard";
        public const string Status = "statechart.status";
        public const string Outcome = "statechart.outcome";
        public const string Seq = "statechart.seq";
        public const string ArmedSeq = "statechart.armed_seq";
        public const string CorrelationKey = "statechart.correlation_key";
    }

    /// <summary>The closed set of <see cref="Tags.Outcome"/> values.</summary>
    public static class Outcomes
    {
        public const string Transitioned = "transitioned";
        public const string DroppedStale = "dropped_stale";
        public const string DroppedUnhandled = "dropped_unhandled";
        public const string Error = "error";

        /// <summary>The one mapping between the returned verdict and this frozen tag vocabulary.
        /// Lives here, beside the constants, so a new outcome cannot acquire a second spelling.</summary>
        public static string TagFor(Shokunin.Statecharts.Durable.DispatchOutcome outcome) => outcome switch
        {
            Shokunin.Statecharts.Durable.DispatchOutcome.Transitioned => Transitioned,
            Shokunin.Statecharts.Durable.DispatchOutcome.Failed => Transitioned,
            Shokunin.Statecharts.Durable.DispatchOutcome.DroppedUnhandled => DroppedUnhandled,
            Shokunin.Statecharts.Durable.DispatchOutcome.DroppedStale => DroppedStale,
            _ => Error,
        };
    }

    // The two runtimes (durable ApplyTransitionStep, in-memory StatechartRuntime.Drain) stamp the same
    // transition tags. These helpers are the single implementation both call so the vocabulary cannot
    // drift between them by copy-paste (the exact failure this ADR's frozen-vocabulary thesis guards
    // against). All are null-safe: no listener -> null span -> a cheap no-op.

    /// <summary>Describes the ATTEMPT (from/to/status/guard) -- accurate even if the write later fails,
    /// so it is safe to stamp before the commit. The verdict is <see cref="StampCommitted"/>.</summary>
    public static void StampTransitionAttempt(Activity? span, string from, string to, string status, string? guard)
    {
        if (span is null) return;
        span.SetTag(Tags.FromState, from);
        span.SetTag(Tags.ToState, to);
        span.SetTag(Tags.Status, status);
        if (guard is not null) span.SetTag(Tags.Guard, guard);
    }

    /// <summary>The VERDICT for a committed transition -- MUST be called only AFTER the write lands, so
    /// a span never claims <c>transitioned</c> for a write that threw and rolled back.</summary>
    public static void StampCommitted(Activity? span, long seq)
    {
        if (span is null) return;
        span.SetTag(Tags.Seq, seq);
        span.SetTag(Tags.Outcome, Outcomes.Transitioned);
    }

    /// <summary>The verdict for an event that matched no transition (the silent "button did nothing").</summary>
    public static void StampUnhandled(Activity? span, string from)
    {
        if (span is null) return;
        span.SetTag(Tags.FromState, from);
        span.SetTag(Tags.Outcome, Outcomes.DroppedUnhandled);
    }
}
