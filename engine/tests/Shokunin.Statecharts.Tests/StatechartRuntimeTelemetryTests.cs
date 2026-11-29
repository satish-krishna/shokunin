using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

/// <summary>
/// Trace/log parity for the in-memory <see cref="StatechartRuntime"/> (Plan 1): it emits the SAME
/// <c>statechart.dispatch</c> span vocabulary and the SAME structured logs as the durable dispatcher,
/// so a host swapping runtimes sees one observability surface (this repo's parity value). Asserts
/// observable span/log behavior, not counters.
/// </summary>
public class StatechartRuntimeTelemetryTests
{
    private const string Json = """
    {
      "entityType": "sample", "version": 1, "initial": "wait",
      "states": {
        "wait": { "on": { "approved": [ { "to": "done" } ] } },
        "done": { "terminal": true }
      }
    }
    """;

    private sealed class NoEmitInvoker : IActivityInvoker
    {
        public IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity) => Array.Empty<StateEvent>();
    }

    private sealed class ListLogger<T>(ConcurrentQueue<(LogLevel Level, string Message)> sink) : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => sink.Enqueue((logLevel, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private static StatechartRuntime Runtime(
        InMemoryEntityStore store, ILogger<StatechartRuntime> logger)
    {
        var def = new StatechartLoader().Load(Json);
        return new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new NoEmitInvoker(), () => DateTimeOffset.UnixEpoch, logger);
    }

    // ActivityListener is process-global and this project runs test classes in parallel, so the
    // listener sees dispatch spans from sibling tests too. Every assertion filters captured spans to
    // this test's globally-unique entity id -- never a bare ContainSingle on the operation name.
    private static string UniqueId() => "tel-" + Guid.NewGuid().ToString("N");

    private static Activity DispatchSpanFor(ConcurrentQueue<Activity> spans, string id) =>
        spans.Where(a => a.OperationName == "statechart.dispatch"
                         && (string?)a.GetTagItem("statechart.entity_id") == id)
             .Should().ContainSingle().Subject;

    [Fact]
    public void Dispatch_emits_a_dispatch_span_and_a_log_for_a_committed_transition()
    {
        var id = UniqueId();
        var store = new InMemoryEntityStore();
        var logSink = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var rt = Runtime(store, new ListLogger<StatechartRuntime>(logSink));
        rt.Create(id, new JsonObject());

        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Shokunin.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        rt.Dispatch(id, new StateEvent("approved", By: "user:jane"));

        var span = DispatchSpanFor(spans, id);
        span.GetTagItem("statechart.outcome").Should().Be("transitioned");
        span.GetTagItem("statechart.from_state").Should().Be("wait");
        span.GetTagItem("statechart.to_state").Should().Be("done");

        logSink.Should().Contain(
            e => e.Level == LogLevel.Information && e.Message.Contains("wait") && e.Message.Contains("done"));
    }

    [Fact]
    public void Dispatch_emits_a_dropped_unhandled_span_for_an_unmatched_event()
    {
        var id = UniqueId();
        var store = new InMemoryEntityStore();
        var logSink = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var rt = Runtime(store, new ListLogger<StatechartRuntime>(logSink));
        rt.Create(id, new JsonObject());

        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Shokunin.Statecharts",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        rt.Dispatch(id, new StateEvent("totally.unhandled"));

        DispatchSpanFor(spans, id).GetTagItem("statechart.outcome").Should().Be("dropped_unhandled");
    }
}
