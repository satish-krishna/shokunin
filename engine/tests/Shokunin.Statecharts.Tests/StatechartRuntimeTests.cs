using System;
using System.Collections.Generic;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartRuntimeTests
{
    // a -> (auto activity emits go) -> b(terminal)
    private const string Auto = """
    {
      "entityType": "sample", "version": 1, "initial": "a",
      "states": {
        "a": { "activity": "a-wf", "on": { "go": [ { "to": "b" } ] } },
        "b": { "terminal": true }
      }
    }
    """;

    private sealed class FakeInvoker(Func<string, IReadOnlyList<StateEvent>> script) : IActivityInvoker
    {
        public IReadOnlyList<StateEvent> Invoke(string activityId, EntityInstance entity) => script(activityId);
    }

    private static StatechartRuntime Runtime(string json, IActivityInvoker inv)
    {
        var def = new StatechartLoader().Load(json);
        return new StatechartRuntime(def, new InMemoryEntityStore(), new BinderRegistry().Resolve("jmespath"),
            inv, () => DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void Automated_activity_drives_to_terminal_and_marks_completed()
    {
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(Auto);
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => new[] { new StateEvent("go") }), () => DateTimeOffset.UnixEpoch);

        var e = rt.Create("e1", new JsonObject());

        store.Load("e1")!.State.Should().Be("b");
        store.Load("e1")!.Status.Should().Be(EntityStatus.Completed);
    }

    [Fact]
    public void State_without_an_activity_waits_on_a_human_then_resumes_on_the_event()
    {
        const string json = """
        {
          "entityType": "sample", "version": 1, "initial": "wait",
          "states": {
            "wait": { "on": { "approved": [ { "to": "done" } ] } },
            "done": { "terminal": true }
          }
        }
        """;
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(json);
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => Array.Empty<StateEvent>()), () => DateTimeOffset.UnixEpoch);

        rt.Create("e1", new JsonObject());
        store.Load("e1")!.Status.Should().Be(EntityStatus.WaitingOnHuman);

        rt.Dispatch("e1", new StateEvent("approved", By: "user:jane"));
        store.Load("e1")!.State.Should().Be("done");
        store.Load("e1")!.Status.Should().Be(EntityStatus.Completed);
        store.Log("e1")[^1].By.Should().Be("user:jane");

        // Task-1 fast-follow: TransitionRecord.Seq records the PRE-advance seq (the fence the write
        // was made at -- 0 for this entity's first-ever transition), not the post-advance seq (1)
        // the entity itself ends up at. Pins StatechartRuntime.Drain's `entity.Seq` capture ordering
        // (captured before SaveWithLog runs -- see its own comment) against a future regression that
        // moved the capture to after the write.
        store.Log("e1")[0].Seq.Should().Be(0);
    }

    [Fact]
    public void Event_payload_merges_into_data_before_the_guard_reads_it()
    {
        const string json = """
        {
          "entityType": "sample", "version": 1, "initial": "s",
          "dataSchema": { "type": "object", "properties": { "risk": { "type": "string" } } },
          "states": {
            "s": { "on": { "decided": [ { "when": "data.risk == 'high'", "to": "hi" }, { "to": "lo" } ] } },
            "hi": { "terminal": true }, "lo": { "terminal": true }
          }
        }
        """;
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(json);
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => Array.Empty<StateEvent>()), () => DateTimeOffset.UnixEpoch);

        rt.Create("e1", new JsonObject());
        rt.Dispatch("e1", new StateEvent("decided", new JsonObject { ["risk"] = "high" }));
        store.Load("e1")!.State.Should().Be("hi");
    }

    [Fact]
    public void Unhandled_event_in_current_state_is_a_no_op()
    {
        var store = new InMemoryEntityStore();
        var def = new StatechartLoader().Load(Auto);
        // activity emits nothing, so the entity rests in 'a' waiting
        var rt = new StatechartRuntime(def, store, new BinderRegistry().Resolve("jmespath"),
            new FakeInvoker(_ => Array.Empty<StateEvent>()), () => DateTimeOffset.UnixEpoch);
        rt.Create("e1", new JsonObject());
        var before = store.Load("e1")!;

        rt.Dispatch("e1", new StateEvent("nonsense"));
        var after = store.Load("e1")!;
        after.State.Should().Be(before.State);
        after.Seq.Should().Be(before.Seq);   // no write happened
    }
}
