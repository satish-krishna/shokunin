# Kata Orchestration — Slice 1 Spine Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Orchestrate a `kata` agent-run as a durable, event-parked workflow step that lands the agent's `result.json` verdict in workflow data and branches on it — proving the binding model against a real agent, recording (not acting on) the decision.

**Architecture:** The engine (`Shokunin.Workflows`) gains ONE generic, agent-agnostic primitive — a `waitFor` step shape that parks on a workflow-core external event and lands its payload in `Data`. Everything kata-specific lives in the service (`Shokunin.Modules.Workflows`): a `KataLaunchStep` (a `SchemaStep`) that fires the run and records a correlation key, an `IKataLauncher` + in-process runner that drives the binary and calls `host.PublishEvent`, and a `triage-workflow.json` authored as `launch → waitFor → downstream branch → record`.

**Tech Stack:** .NET 10, workflow-core 3.14.0 (unmodified), Newtonsoft JSON (JObject data), MongoDB (persistence), xUnit + FluentAssertions + EphemeralMongo (tests), FastEndpoints (service transport).

**Spec:** `docs/superpowers/specs/2026-08-19-kata-orchestration-design.md`

## Global Constraints

- **Never fork workflow-core.** Every customization goes through public extension points (ADR-0002). If the event path cannot be reached through the public API, that is a wall to surface — stop and redesign the runner seam, do not fork.
- **The engine stays agent-agnostic.** Nothing named "kata", "triage", or "result.json" may appear in `Shokunin.Workflows` (the engine library). Kata-specifics live only in `Shokunin.Modules.Workflows` (the service). This is the ADR-0001 library/service split.
- **.NET 10**, SDK pinned to **10.0.102** via `global.json`. Build and test with `dotnet test Shokunin.sln`.
- **Behavior tests, not internal counters.** Assert observable outcomes (final `Data`, which step ran, workflow status) read fresh from the persistence store — never internal call counts. A green suite here has shipped fake-green before.
- **Mongo tests:** each test uses its own `databaseName` (e.g. `"shokunin_waitfor_race"`); never remove the `xunit.runner.json` that serializes collections (two `mongod` under parallel load is a real flake source).
- **Slice 1 is the read-only spine:** katas are read-only; both branches **record** a decision (write a `TriageDecision`), they do not act. **No deadline** on the wait — a dead kata parks the workflow forever (manual terminate/restart is the accepted recovery).
- **Steps are DI-constructed:** register concrete step types in the `StepTypeRegistry` dictionary and as DI transients.
- **`waitFor` is a leaf, not a branch point** (stock `WaitFor` emits `Next()` with null `OutcomeValue`). It lands the event payload at an `outputPath`; a downstream step branches.
- Docs: US English, no hard word-wrap (one line per paragraph).

---

### Task 1: Extract the location writer (behavior-preserving enabling refactor)

`SchemaStep.WriteOutput` writes a value at a simple JSONPath via a private `WriteAtPath`/`ParseSimpleLocationPath`. `EventWaitStep` (Task 2) needs the identical write. Extract it to a shared internal helper so the proven write path is not duplicated, keeping `SchemaStep` behavior byte-for-byte identical.

**Files:**
- Create: `engine/src/Shokunin.Workflows/Paths/LocationWriter.cs`
- Modify: `engine/src/Shokunin.Workflows/Steps/SchemaStep.cs:163-214` (delegate the two private methods to `LocationWriter`)
- Test: existing `engine/tests/Shokunin.Workflows.Tests/SchemaStepTests.cs` and `LoaderLeafTests.cs` are the regression guard — they must stay green with zero changes.

**Interfaces:**
- Produces: `internal static class LocationWriter { public static void WriteAtPath(JObject root, string path, JToken value); }` in namespace `Shokunin.Workflows.Paths`.

- [ ] **Step 1: Run the existing SchemaStep tests to capture the green baseline**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~SchemaStepTests|FullyQualifiedName~LoaderLeafTests"`
Expected: PASS (this is the behavior we must preserve).

- [ ] **Step 2: Create `LocationWriter` by moving the two private methods verbatim**

```csharp
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Shokunin.Workflows.Paths;

/// <summary>
/// Writes a value at a simple dotted JSONPath location inside a JObject, creating missing
/// intermediate objects. Shared by <see cref="Steps.SchemaStep{TInput,TOutput}"/>'s OutputPath
/// write and the generic <c>waitFor</c> shape's EventData landing, so the one proven write path
/// is not duplicated. Grammar via <see cref="SimpleLocationPathGrammar"/>.
/// </summary>
internal static class LocationWriter
{
    public static void WriteAtPath(JObject root, string path, JToken value)
    {
        var segments = ParseSimpleLocationPath(path);
        var current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            if (current[segment] is not JObject next)
            {
                next = new JObject();
                current[segment] = next;
            }
            current = next;
        }
        current[segments[^1]] = value;
    }

    // Body copied verbatim from SchemaStep.ParseSimpleLocationPath (same diagnostics, same grammar).
    private static List<string> ParseSimpleLocationPath(string path)
    {
        if (!SimpleLocationPathGrammar.TryParse(path, out var segments, out var failureReason))
        {
            throw failureReason switch
            {
                SimpleLocationPathGrammar.FailureReason.MissingDollarPrefix => new System.InvalidOperationException(
                    $"OutputPath '{path}' is not a valid JSONPath location: it must start with '$'."),
                SimpleLocationPathGrammar.FailureReason.BareRoot => new System.InvalidOperationException(
                    $"OutputPath '{path}' selects the whole document. Use a null/empty OutputPath " +
                    "instead of '$' to merge the output at root."),
                SimpleLocationPathGrammar.FailureReason.InvalidCharacters => new System.InvalidOperationException(
                    $"OutputPath '{path}' is not a simple JSONPath location -- filters, wildcards, and " +
                    "array indexers are query constructs and are not valid write targets. Use a simple " +
                    "dotted path such as '$.order.decision'."),
                SimpleLocationPathGrammar.FailureReason.MissingDotAfterDollar => new System.InvalidOperationException(
                    $"OutputPath '{path}' is not a valid JSONPath location: expected '.' after '$'."),
                _ => new System.InvalidOperationException($"OutputPath '{path}' does not name any property."),
            };
        }
        return new List<string>(segments);
    }
}
```

- [ ] **Step 3: Change `SchemaStep` to delegate**

In `SchemaStep.WriteOutput`, replace the `WriteAtPath(data, OutputPath, JToken.FromObject(output!));` call target so it calls `LocationWriter.WriteAtPath(...)`, and delete the now-unused private `WriteAtPath` and `ParseSimpleLocationPath` methods from `SchemaStep`. Add `using Shokunin.Workflows.Paths;` if not present (it already imports it for `SimpleLocationPathGrammar`).

- [ ] **Step 4: Run the regression tests — behavior must be unchanged**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~SchemaStepTests|FullyQualifiedName~LoaderLeafTests|FullyQualifiedName~LoaderForeach"`
Expected: PASS, identical to the Step 1 baseline.

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Workflows/Paths/LocationWriter.cs engine/src/Shokunin.Workflows/Steps/SchemaStep.cs
git commit -m "refactor: extract LocationWriter from SchemaStep (behavior-preserving)"
```

---

### Task 2: The generic `EventWaitStep` body + in-memory park/resume

The engine's one new runtime primitive: a `StepBody` that parks on an external event and, on resume, lands the event payload in `Data`. Mirrors stock `WorkflowCore.Primitives.WaitFor` (`park while !EventPublished`, `Next` once published) plus the `OutputPath` write.

**Files:**
- Create: `engine/src/Shokunin.Workflows/Steps/EventWaitStep.cs`
- Test: `engine/tests/Shokunin.Workflows.Tests/EventWaitStepTests.cs`

**Interfaces:**
- Consumes: `LocationWriter.WriteAtPath` (Task 1).
- Produces: `public sealed class EventWaitStep : StepBody` with public settable `string EventName`, `string EventKey`, `string? OutputPath`. Namespace `Shokunin.Workflows.Steps`.

- [ ] **Step 1: Write the failing test (in-memory host, park then publish, payload lands + next runs)**

Model on `TimerTestHarness.BuildInMemoryHost` and the timer tests. This exercises `EventWaitStep` through a hand-built `WorkflowDefinition` so it does not yet depend on the loader (Task 3).

```csharp
using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class EventWaitStepTests
{
    private sealed class WaitDef : IWorkflow<JObject>
    {
        public string Id => "eventwait-inmemory";
        public int Version => 1;
        public void Build(IWorkflowBuilder<JObject> builder) =>
            builder.StartWith<EventWaitStep>(s =>
            {
                s.Input(x => x.EventName, _ => "kata.done");
                s.Input(x => x.EventKey, _ => "corr-1");
                s.Input(x => x.OutputPath, _ => "$.outcome");
            });
    }

    [Fact]
    public async Task Parks_on_event_then_lands_payload_and_completes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var provider = services.BuildServiceProvider();

        var host = provider.GetRequiredService<IWorkflowHost>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        host.RegisterWorkflow<WaitDef, JObject>();
        host.Start();
        try
        {
            var id = await host.StartWorkflow("eventwait-inmemory", new JObject());

            // It must PARK (not complete) until the event is published.
            await Task.Delay(500);
            var parked = await persistence.GetWorkflowInstance(id);
            parked.Status.Should().Be(WorkflowStatus.Runnable);
            ((JObject)parked.Data)["outcome"].Should().BeNull();

            // Publish the event the step is waiting on.
            await host.PublishEvent("kata.done", "corr-1", new JObject { ["severity"] = "high" });

            var done = await WaitForCompletionOrTimeout(persistence, id, TimeSpan.FromSeconds(10));
            done.Status.Should().Be(WorkflowStatus.Complete);
            ((JObject)done.Data)["outcome"]!["severity"]!.Value<string>().Should().Be("high");
        }
        finally { host.Stop(); }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("never persisted");
    }
}
```

- [ ] **Step 2: Run it — verify it fails (EventWaitStep does not exist)**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~EventWaitStepTests"`
Expected: FAIL to compile / `EventWaitStep` not found.

- [ ] **Step 3: Implement `EventWaitStep`**

```csharp
using System;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Paths;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Steps;

/// <summary>
/// A generic event-wait leaf: parks on a workflow-core external event, and on resume writes the
/// event payload into the workflow JObject at <see cref="OutputPath"/>, then continues. Mirrors
/// <c>WorkflowCore.Primitives.WaitFor</c> (park while the pointer's event is unpublished, Next once
/// published) plus the payload landing. Agent-agnostic: knows nothing of kata. EffectiveDate is
/// DateTime.MinValue so an event published BEFORE this step subscribes still matches (the
/// publish-before-subscribe race — see WaitForRaceTests).
/// </summary>
public sealed class EventWaitStep : StepBody
{
    public string EventName { get; set; } = default!;
    public string EventKey { get; set; } = default!;
    public string? OutputPath { get; set; }

    public override ExecutionResult Run(IStepExecutionContext ctx)
    {
        if (!ctx.ExecutionPointer.EventPublished)
        {
            return ExecutionResult.WaitForEvent(EventName, EventKey, DateTime.MinValue);
        }

        if (ctx.Workflow.Data is not JObject data)
        {
            throw new InvalidOperationException(
                "EventWaitStep requires ctx.Workflow.Data to be a JObject directly (ADR-0003).");
        }

        var payload = ctx.ExecutionPointer.EventData;
        var token = payload is null ? JValue.CreateNull() : JToken.FromObject(payload);

        if (string.IsNullOrEmpty(OutputPath))
        {
            if (token is JObject obj)
            {
                data.Merge(obj, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
            }
            // A non-object payload with no OutputPath has nowhere to merge; require OutputPath for scalars.
        }
        else
        {
            LocationWriter.WriteAtPath(data, OutputPath, token);
        }

        return ExecutionResult.Next();
    }
}
```

(Add `using Newtonsoft.Json.Linq;` covers `JsonMergeSettings`/`MergeArrayHandling` via `Newtonsoft.Json`; add `using Newtonsoft.Json;` for the merge settings types.)

- [ ] **Step 4: Run it — verify it passes**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~EventWaitStepTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Workflows/Steps/EventWaitStep.cs engine/tests/Shokunin.Workflows.Tests/EventWaitStepTests.cs
git commit -m "feat: generic EventWaitStep — park on external event, land payload in Data"
```

---

### Task 3: The `waitFor` shape (loader) — marker, strategy, EventKey binding, registration

Make the `EventWaitStep` authorable from JSON. Add a `waitFor` shape marker to `StepDefinition`, a `WaitForStrategy : IStepShapeStrategy` that builds a `WorkflowStep<EventWaitStep>` (EventName constant, EventKey literal-or-path, OutputPath, `next` continuation, `ErrorBehavior = Terminate`), an `EventKeyBinding` helper (string literal-or-path, mirroring `IntervalBinding`), and register the strategy before `SchemaStepStrategy`.

**Files:**
- Modify: `engine/src/Shokunin.Workflows/Loading/ShokuninDefinition.cs` (add `WaitForDefinition` + the `WaitFor` marker property)
- Create: `engine/src/Shokunin.Workflows/Loading/EventKeyBinding.cs`
- Create: `engine/src/Shokunin.Workflows/Loading/Shapes/WaitForStrategy.cs`
- Modify: `engine/src/Shokunin.Workflows/Loading/ShokuninDefinitionLoader.cs:207-221` (construct + register `_waitForStrategy` before `_schemaStrategy`)
- Test: `engine/tests/Shokunin.Workflows.Tests/LoaderWaitForTests.cs`

**Interfaces:**
- Consumes: `EventWaitStep` (Task 2); `IntervalBinding`/`StepInputs` patterns.
- Produces: JSON step shape `{ "id": "...", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "$.kata.correlationKey" }, "outputPath": "$.outcome", "next": "..." }`. A `WaitForDefinition { string Event; string Key; }`. `EventKeyBinding.AddEventKey(WorkflowStep, string propertyName, string rawValue, IPathBinder, string workflowId, string stepId)`.

- [ ] **Step 1: Write the failing loader test (parse + load + end-to-end park/resume through the loader)**

Model on `LoaderDelayTests` (parse) and the `EventWaitStepTests` runtime. Use the in-memory `BuildHost` variant so this is fast.

```csharp
using System;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Workflows.Loading;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class LoaderWaitForTests
{
    private const string Json = """
    {
      "id": "loader-waitfor",
      "version": 1,
      "steps": [
        { "id": "seed", "stepType": "SetKey", "outputPath": "$.kata", "next": "wait" },
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "$.kata.correlationKey" }, "outputPath": "$.outcome", "next": "done" },
        { "id": "done", "stepType": "MarkDone", "outputPath": "$.done" }
      ]
    }
    """;

    [Fact]
    public async Task WaitFor_step_parks_then_resumes_with_event_key_bound_from_data()
    {
        // BuildInMemoryHost registering SetKey (writes {correlationKey:"c-42"} to $.kata) and MarkDone.
        var (provider, loader) = TimerTestHarness.BuildInMemoryHost(
            new ServiceCollection(),
            ("SetKey", typeof(SetKeyStep)),
            ("MarkDone", typeof(MarkDoneStep)));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        host.RegisterWorkflow(loader.Load(Json));
        host.Start();
        try
        {
            var id = await host.StartWorkflow("loader-waitfor", new JObject());

            // Parks: $.kata.correlationKey is set, $.outcome not yet.
            var parked = await WaitUntil(persistence, id, d => d["kata"]?["correlationKey"] != null, TimeSpan.FromSeconds(5));
            ((JObject)parked.Data)["outcome"].Should().BeNull();

            // The key the loader bound must match what the seed step wrote.
            await host.PublishEvent("kata.done", "c-42", new JObject { ["severity"] = "low" });

            var done = await WaitForCompletionOrTimeout(persistence, id, TimeSpan.FromSeconds(10));
            done.Status.Should().Be(WorkflowStatus.Complete);
            ((JObject)done.Data)["outcome"]!["severity"]!.Value<string>().Should().Be("low");
            ((JObject)done.Data)["done"].Should().NotBeNull();
        }
        finally { host.Stop(); }
    }

    // SetKeyStep, MarkDoneStep: tiny SchemaStep<JObject,...> test doubles (see LoaderLeafTests' step doubles).
    // WaitUntil / WaitForCompletionOrTimeout: copy from TimerDurabilityTests.
}
```

- [ ] **Step 2: Run it — verify it fails (waitFor marker unrecognized → SchemaStepStrategy tries to resolve "noop" as a branch/leaf and mis-handles, or unknown property ignored)**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~LoaderWaitForTests"`
Expected: FAIL.

- [ ] **Step 3: Add the `WaitForDefinition` + marker to `StepDefinition`**

In `ShokuninDefinition.cs`, add (mirroring the `Recur`/`RecurDefinition` pair):

```csharp
/// <summary>WAITFOR SHAPE. Presence makes this a leaf `waitFor` step: it parks on the named
/// external event keyed by <see cref="WaitForDefinition.Key"/> and, on resume, lands the event
/// payload at <see cref="OutputPath"/>, then continues via <see cref="Next"/>. Not a branch point
/// and not a container (`do`/`outcomes` rejected).</summary>
[JsonProperty("waitFor")]
public WaitForDefinition? WaitFor { get; set; }
```

And a new class alongside `RecurDefinition`:

```csharp
public sealed class WaitForDefinition
{
    /// <summary>The external event name to wait on (literal).</summary>
    [JsonProperty("event", Required = Required.Always)]
    public string Event { get; set; } = default!;

    /// <summary>The event key: a JSONPath (starts with '$') read from Data at runtime, or a literal.</summary>
    [JsonProperty("key", Required = Required.Always)]
    public string Key { get; set; } = default!;
}
```

- [ ] **Step 4: Add `EventKeyBinding` (string literal-or-path)**

```csharp
using System;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Binding;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Loading;

/// <summary>Binds a string step-body property from either a literal or a JSONPath read from Data at
/// runtime (a path starts with '$'). Mirrors <see cref="IntervalBinding"/> but for a string, used by
/// <see cref="Shapes.WaitForStrategy"/> to wire EventKey.</summary>
internal static class EventKeyBinding
{
    public static void AddEventKey<TStepBody>(
        WorkflowStep step, string propertyName, string rawValue,
        IPathBinder binder, string workflowId, string stepId)
    {
        if (!rawValue.StartsWith("$", StringComparison.Ordinal))
        {
            StepInputs.AddConstantObjectInput(step, typeof(TStepBody), propertyName, rawValue);
            return;
        }

        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)), selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(rawValue, typeof(string)));
        // JToken -> string via ToString(); a null match throws a clear diagnostic at runtime.
        var toStringCall = Expression.Call(
            typeof(EventKeyBinding).GetMethod(nameof(Coerce))!,
            selectCall, Expression.Constant(workflowId), Expression.Constant(stepId), Expression.Constant(rawValue));
        var source = Expression.Lambda(toStringCall, dataParam);

        var property = typeof(TStepBody).GetProperty(propertyName)!;
        var stepParam = Expression.Parameter(typeof(TStepBody), "s");
        var target = Expression.Lambda(Expression.Property(stepParam, property), stepParam);
        step.Inputs.Add(new MemberMapParameter(source, target));
    }

    public static string Coerce(JToken? token, string workflowId, string stepId, string expr)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': waitFor step '{stepId}' event key path '{expr}' matched no value in Data.");
        }
        return token.ToObject<string>()!;
    }
}
```

- [ ] **Step 5: Add `WaitForStrategy`** (model on `DelayStrategy` — a leaf, `ErrorBehavior = Terminate`, null-matching `next` continuation)

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Shokunin.Workflows.Steps;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Loading.Shapes;

internal sealed class WaitForStrategy : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.WaitFor is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => Enumerable.Empty<StepDefinition>();

    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.WaitFor is not null) ValidateWaitForShape(s, ctx.WorkflowId);
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateWaitForShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<EventWaitStep>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
            // A bad event-key path (Coerce throws) must end the INSTANCE Terminated, never
            // workflow-core's uncapped Retry default (ADR-0009), like every other shape here.
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        StepInputs.AddConstantObjectInput(container, typeof(EventWaitStep), nameof(EventWaitStep.EventName), step.WaitFor!.Event);
        EventKeyBinding.AddEventKey<EventWaitStep>(container, nameof(EventWaitStep.EventKey), step.WaitFor!.Key, ctx.Binder, ctx.WorkflowId, step.Id);
        if (!string.IsNullOrEmpty(step.OutputPath))
        {
            StepInputs.AddConstantObjectInput(container, typeof(EventWaitStep), nameof(EventWaitStep.OutputPath), step.OutputPath);
        }

        // Post-wait continuation (leaf shape): null-matching ValueOutcome -> `next`, identical to DelayStrategy.
        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': waitFor step '{step.Id}' declares next '{step.Next}', " +
                    "which does not match any step id in this workflow.");
            }
            container.Outcomes.Add(new ValueOutcome
            {
                Value = (Expression<Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = step.Next,
            });
        }

        ctx.Definition.Steps.Add(container);
    }

    private static void ValidateWaitForShape(StepDefinition step, string workflowId)
    {
        if (step.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(step.OutcomeFrom) || !string.IsNullOrEmpty(step.Default))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': waitFor step '{step.Id}' declares outcomes/outcomeFrom/default. " +
                "A waitFor is a leaf that lands its payload; branch on it in a downstream step.");
        }
        if (step.Do is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': waitFor step '{step.Id}' declares a 'do' body. A waitFor is a leaf pause.");
        }
    }
}
```

- [ ] **Step 6: Register `WaitForStrategy` before `SchemaStepStrategy`** in `ShokuninDefinitionLoader.cs`

Add the field, construct it (`_waitForStrategy = new WaitForStrategy();`), and insert it into the `_strategies` array immediately before `_schemaStrategy`:

```csharp
_strategies = new IStepShapeStrategy[]
{
    _foreachStrategy, _ifStrategy, _whileStrategy, _parallelStrategy, _delayStrategy, _recurStrategy,
    _scheduleStrategy, _waitForStrategy, _schemaStrategy,
};
```

- [ ] **Step 7: Run the loader test — verify it passes**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~LoaderWaitForTests"`
Expected: PASS.

- [ ] **Step 8: Add a shape-validation test** (waitFor with `do` or `outcomes` throws at Load)

Add to `LoaderWaitForTests` a test asserting `loader.Load(json)` throws `InvalidOperationException` for a waitFor step carrying `outcomes`, and another for one carrying `do`. Run and verify PASS.

- [ ] **Step 9: Commit**

```bash
git add engine/src/Shokunin.Workflows/Loading/ShokuninDefinition.cs engine/src/Shokunin.Workflows/Loading/EventKeyBinding.cs engine/src/Shokunin.Workflows/Loading/Shapes/WaitForStrategy.cs engine/src/Shokunin.Workflows/Loading/ShokuninDefinitionLoader.cs engine/tests/Shokunin.Workflows.Tests/LoaderWaitForTests.cs
git commit -m "feat: generic waitFor step shape on the stock event primitive"
```

---

### Task 4: The publish-before-subscribe RACE test (Mongo) — NON-NEGOTIABLE

With no deadline, a hang is the only failure signal, so we must prove a hang means "kata died", never "the event was dropped on a good run". This test publishes the event BEFORE the workflow reaches its `waitFor` and asserts it still resumes — verifying workflow-core matches a stored event to a later subscription (EffectiveDate = MinValue) under Mongo. If this cannot go green on the public API, that is the wall (ADR-0002): stop and redesign the runner seam, do not fork.

**Files:**
- Test: `engine/tests/Shokunin.Workflows.Tests/WaitForRaceTests.cs`

- [ ] **Step 1: Write the failing test**

Use the Mongo `BuildHost` (from `LoaderBranchingTests`) with a per-test database. Force the "publish first" ordering with a `delay` step in front of the `waitFor`, so the event is published while the instance is still parked on the delay (before it ever subscribes to the event).

```csharp
[Fact]
public async Task Event_published_before_subscription_still_resumes_the_workflow()
{
    const string json = """
    {
      "id": "waitfor-race",
      "version": 1,
      "steps": [
        { "id": "settle", "stepType": "noop", "delay": "00:00:03", "next": "wait" },
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "race-key" }, "outputPath": "$.outcome", "next": "done" },
        { "id": "done", "stepType": "MarkDone", "outputPath": "$.done" }
      ]
    }
    """;
    const string databaseName = "shokunin_waitfor_race";

    using var provider = BuildHost(_fixture, databaseName, /* binder, stepTypes, MarkDone */ ...);
    var host = provider.GetRequiredService<IWorkflowHost>();
    var persistence = provider.GetRequiredService<IPersistenceProvider>();
    var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
    var registry = provider.GetRequiredService<IWorkflowRegistry>();
    registry.RegisterWorkflow(loader.Load(json));
    host.Start();
    try
    {
        var id = await host.StartWorkflow("waitfor-race", new JObject());

        // Publish IMMEDIATELY — the instance is still parked on the 3s delay, has not subscribed yet.
        await host.PublishEvent("kata.done", "race-key", new JObject { ["severity"] = "high" });

        // If workflow-core drops an event with no matching subscriber, this hangs and times out.
        var done = await WaitForCompletionOrTimeout(persistence, id, TimeSpan.FromSeconds(20));
        done.Status.Should().Be(WorkflowStatus.Complete);
        ((JObject)done.Data)["outcome"]!["severity"]!.Value<string>().Should().Be("high");
    }
    finally { host.Stop(); }
}
```

- [ ] **Step 2: Run it**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~WaitForRaceTests"`
Expected: PASS if workflow-core holds stored events for late subscribers (the happy expectation). If it FAILS (times out), STOP — this is the wall. Record the finding, then investigate the EffectiveDate/event-persistence semantics before proceeding. Do not fork workflow-core.

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Workflows.Tests/WaitForRaceTests.cs
git commit -m "test: publish-before-subscribe race — waitFor resumes on a stored event"
```

---

### Task 5: Durable park + host restart + PublishEvent resume (Mongo)

Mirror `TimerDurabilityTests.Delay_parks_in_mongo_and_resumes_after_host_restart` for the event path: park on `waitFor`, kill the host, restart a fresh host on the same Mongo database, publish the event, assert resume and payload landing. Proves the parked instance survives a restart and the event round-trips through Mongo persistence.

**Files:**
- Test: `engine/tests/Shokunin.Workflows.Tests/WaitForDurabilityTests.cs`

- [ ] **Step 1: Write the failing test** (two-host pattern, verbatim structure from `TimerDurabilityTests`)

```csharp
[Fact]
public async Task WaitFor_parks_in_mongo_and_resumes_after_host_restart_when_event_published()
{
    const string json = """
    {
      "id": "waitfor-restart",
      "version": 1,
      "steps": [
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "restart-key" }, "outputPath": "$.outcome", "next": "done" },
        { "id": "done", "stepType": "MarkDone", "outputPath": "$.done" }
      ]
    }
    """;
    const string databaseName = "shokunin_waitfor_restart";
    string workflowId;

    using (var provider1 = BuildHost(_fixture, databaseName, ...))
    {
        var host1 = provider1.GetRequiredService<IWorkflowHost>();
        var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
        var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
        provider1.GetRequiredService<IWorkflowRegistry>().RegisterWorkflow(loader1.Load(json));
        host1.Start();
        try
        {
            workflowId = await host1.StartWorkflow("waitfor-restart", new JObject());
            // Let it reach and persist the parked wait, then simulate process death.
            await Task.Delay(1000);
            var parked = await persistence1.GetWorkflowInstance(workflowId);
            parked.Status.Should().Be(WorkflowStatus.Runnable);
            ((JObject)parked.Data)["outcome"].Should().BeNull();
        }
        finally { host1.Stop(); }
    }

    using var provider2 = BuildHost(_fixture, databaseName, ...);
    var host2 = provider2.GetRequiredService<IWorkflowHost>();
    var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
    var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
    provider2.GetRequiredService<IWorkflowRegistry>().RegisterWorkflow(loader2.Load(json));
    host2.Start();
    try
    {
        await host2.PublishEvent("kata.done", "restart-key", new JObject { ["severity"] = "medium" });
        var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(15));
        completed.Status.Should().Be(WorkflowStatus.Complete);
        ((JObject)completed.Data)["outcome"]!["severity"]!.Value<string>().Should().Be("medium");
        ((JObject)completed.Data)["done"].Should().NotBeNull();
    }
    finally { host2.Stop(); }
}
```

- [ ] **Step 2: Run it**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~WaitForDurabilityTests"`
Expected: PASS. If the event payload does not survive the Mongo round-trip as a JObject, change the publish payload to a JSON string and have callers land/parse a string — record the finding in the test. (This is the "verify the serialization wall" the spec calls for.)

- [ ] **Step 3: Full engine suite green**

Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~Shokunin.Workflows.Tests"`
Expected: PASS (all prior 155 + the new waitFor tests).

- [ ] **Step 4: Commit**

```bash
git add engine/tests/Shokunin.Workflows.Tests/WaitForDurabilityTests.cs
git commit -m "test: waitFor durable park survives host restart and resumes on published event"
```

---

### Task 6: Service — the triage decision store (the read-only side effect)

Slice 1 records the decision, does not act. Mirror the `ToyRecord`/`IToyRecordStore`/`MongoToyRecordStore` triple.

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows/Domain/TriageDecision.cs`
- Create: `service/src/Shokunin.Modules.Workflows/Domain/ITriageDecisionStore.cs`
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/MongoTriageDecisionStore.cs`
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` (register the store)
- Test: `service/tests/Shokunin.IntegrationTests/TriageDecisionStoreTests.cs`

**Interfaces:**
- Produces: `TriageDecision { string Id; string Severity; string RecommendedAction; string Decision; DateTime CreatedUtc; }`; `ITriageDecisionStore { Task Save(TriageDecision, CancellationToken); Task<IReadOnlyList<TriageDecision>> All(CancellationToken); }`.

- [ ] **Step 1: Write the failing round-trip test** (mirror `ToyRecordStoreTests`, EphemeralMongo, `DatabaseName = "shokunin_triage_store_test"`).

```csharp
[Fact]
public async Task Save_and_read_back_a_triage_decision()
{
    // EphemeralMongo runner (mirror ToyRecordStoreTests setup).
    var store = new MongoTriageDecisionStore(new MongoClient(connectionString),
        Options.Create(new WorkflowsOptions { DatabaseName = "shokunin_triage_store_test" }));
    var decision = new TriageDecision { Id = Guid.NewGuid().ToString(), Severity = "high",
        RecommendedAction = "escalate", Decision = "would-escalate", CreatedUtc = DateTime.UtcNow };
    await store.Save(decision, CancellationToken.None);
    var all = await store.All(CancellationToken.None);
    all.Should().ContainSingle().Which.Decision.Should().Be("would-escalate");
}
```

- [ ] **Step 2: Run it — fails (types missing).** Run: `dotnet test Shokunin.sln --filter "FullyQualifiedName~TriageDecisionStoreTests"` → FAIL.

- [ ] **Step 3: Implement `TriageDecision`, `ITriageDecisionStore`, `MongoTriageDecisionStore`** (collection `"triage_decisions"`, verbatim shape of `MongoToyRecordStore`).

- [ ] **Step 4: Register in `WorkflowsModule.Register`:** `services.AddSingleton<ITriageDecisionStore, MongoTriageDecisionStore>();`

- [ ] **Step 5: Run it — passes.** Then commit.

```bash
git add service/src/Shokunin.Modules.Workflows/Domain/TriageDecision.cs service/src/Shokunin.Modules.Workflows/Domain/ITriageDecisionStore.cs service/src/Shokunin.Modules.Workflows/Infrastructure/MongoTriageDecisionStore.cs service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs service/tests/Shokunin.IntegrationTests/TriageDecisionStoreTests.cs
git commit -m "feat(service): triage decision store (records the decision, slice-1 read-only)"
```

---

### Task 7: Service — `IKataLauncher`, run-spec, outcome contract, and a fake launcher

The kata seam. `IKataLauncher.Launch(spec, correlationKey)` fires a run; when it finishes it calls `host.PublishEvent("kata.done", correlationKey, outcome)`. A `FakeKataLauncher` (test-registered) publishes a configurable outcome asynchronously — this drives all automated service tests without the real binary (Task 10 adds the real runner).

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/IKataLauncher.cs`
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/KataRunSpec.cs`
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/KataOutcome.cs`
- Create: `service/tests/Shokunin.IntegrationTests/Fakes/FakeKataLauncher.cs`

**Interfaces:**
- Produces:
  - `KataRunSpec { string Task; string Workdir; string[] Skills; int MaxTurns; int TimeoutSecs; }`
  - `KataOutcome` — the published event payload as a JObject with shape `{ "exit": "completed|budget|timeout|turnCap|cancelled|error", "verdict": { "severity": "...", "recommendedAction": "..." } }`. Build it via a helper `KataOutcome.Build(string exit, JObject? verdict)` returning a `JObject` (publish a JObject; the durable test in Task 5 proved the round-trip — or switch to a JSON string there and here together).
  - `interface IKataLauncher { void Launch(KataRunSpec spec, string correlationKey); }`
- Consumes: `IWorkflowHost` (for `PublishEvent`), injected into implementations.

- [ ] **Step 1: Define `IKataLauncher`, `KataRunSpec`, `KataOutcome`** (no test yet — these are contracts exercised by Task 8/9).

- [ ] **Step 2: Write `FakeKataLauncher`** (test double): holds an `IWorkflowHost` and a configurable `JObject verdict` + `string exit`; on `Launch`, spawns `Task.Run` that awaits a short delay then `host.PublishEvent("kata.done", correlationKey, KataOutcome.Build(exit, verdict))`. The delay guarantees the workflow parks on `waitFor` before the event arrives (exercising the real park/resume, not a synchronous shortcut).

- [ ] **Step 3: Commit**

```bash
git add service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/ service/tests/Shokunin.IntegrationTests/Fakes/FakeKataLauncher.cs
git commit -m "feat(service): IKataLauncher seam, run-spec, outcome contract, fake launcher"
```

---

### Task 8: Service — `KataLaunchStep` (the launch SchemaStep)

A `SchemaStep` that binds the run-spec input from Data, computes the correlation key from the execution context, calls `IKataLauncher.Launch`, and writes the key to `Data` so the following `waitFor` binds `EventKey` from it.

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/KataLaunchStep.cs`
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` (register step type `"kata-launch"` + DI transient)
- Test: `service/tests/Shokunin.IntegrationTests/KataLaunchStepTests.cs`

**Interfaces:**
- Consumes: `IKataLauncher` (Task 7); `SchemaStep<TInput,TOutput>` base.
- Produces: input DTO `KataLaunchIn { string Task; string Workdir; string[] Skills; int MaxTurns; int TimeoutSecs; }`; output DTO `KataLaunchOut { string CorrelationKey; }`. Step type key `"kata-launch"`.

- [ ] **Step 1: Write the failing test** — a recording fake `IKataLauncher` captures the spec+key; drive the step through an in-memory workflow `launch → (assert)`.

```csharp
[Fact]
public async Task Launch_step_calls_launcher_and_writes_correlation_key_to_data()
{
    // Recording launcher captures (spec, key). Register KataLaunchStep as "kata-launch".
    // Author a 1-step workflow: { "id":"launch","stepType":"kata-launch","inputPath":"$.spec","outputPath":"$.kata" }
    // Seed Data { spec: { task:"triage", workdir:"/repo", skills:["triage-alert"], maxTurns:8, timeoutSecs:600 } }.
    // After completion:
    recording.LastSpec!.Task.Should().Be("triage");
    ((JObject)instance.Data)["kata"]!["correlationKey"]!.Value<string>().Should().NotBeNullOrEmpty();
    recording.LastKey.Should().Be(((JObject)instance.Data)["kata"]!["correlationKey"]!.Value<string>());
}
```

- [ ] **Step 2: Run it — fails.**

- [ ] **Step 3: Implement `KataLaunchStep`** (mirror `CallApiStep`/`WriteRecordStep`)

```csharp
public sealed class KataLaunchIn { public string Task { get; set; } = ""; public string Workdir { get; set; } = "";
    public string[] Skills { get; set; } = System.Array.Empty<string>(); public int MaxTurns { get; set; } public int TimeoutSecs { get; set; } }
public sealed class KataLaunchOut { public string CorrelationKey { get; set; } = ""; }

public sealed class KataLaunchStep : SchemaStep<KataLaunchIn, KataLaunchOut>
{
    private readonly IKataLauncher _launcher;
    public KataLaunchStep(IKataLauncher launcher) => _launcher = launcher;

    protected override Task<KataLaunchOut> Execute(KataLaunchIn input, IStepExecutionContext ctx)
    {
        // Deterministic per instance+step: a recovery re-run recomputes the SAME key (at-least-once
        // launch is inherent — slice-1 katas are read-only, so a double-launch is tolerable).
        var key = $"{ctx.Workflow.Id}::{ctx.Step.ExternalId}";
        _launcher.Launch(new KataRunSpec { Task = input.Task, Workdir = input.Workdir, Skills = input.Skills,
            MaxTurns = input.MaxTurns, TimeoutSecs = input.TimeoutSecs }, key);
        return Task.FromResult(new KataLaunchOut { CorrelationKey = key });
    }
}
```

- [ ] **Step 4: Register** in `WorkflowsModule`: add `["kata-launch"] = typeof(KataLaunchStep)` to the `StepTypeRegistry` dictionary and `services.AddTransient<KataLaunchStep>();`.

- [ ] **Step 5: Run it — passes. Commit.**

```bash
git add service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/KataLaunchStep.cs service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs service/tests/Shokunin.IntegrationTests/KataLaunchStepTests.cs
git commit -m "feat(service): KataLaunchStep — fire the run, record the correlation key"
```

---

### Task 9: Service — `triage-workflow.json`, record steps, and the end-to-end branch (fake launcher)

Wire the whole spine: `launch → waitFor → route(branch on severity) → record`. Two record steps (escalation / remediation) exercise a real branch and record distinct decisions.

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows/triage-workflow.json` (embedded resource)
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Triage/RecordEscalationStep.cs`
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Triage/RecordRemediationStep.cs`
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` (register both step types + transients) and `WorkflowsInitializer.cs` (also load the triage workflow) and the `.csproj` (embed the new json — mirror how `toy-workflow.json` is embedded)
- Test: `service/tests/Shokunin.IntegrationTests/TriageWorkflowTests.cs`

**Interfaces:**
- Consumes: `waitFor` shape (Task 3), `KataLaunchStep` (Task 8), `ITriageDecisionStore` (Task 6), `FakeKataLauncher` (Task 7).

- [ ] **Step 1: Author `triage-workflow.json`**

```json
{
  "id": "triage",
  "version": 1,
  "steps": [
    { "id": "launch", "stepType": "kata-launch", "inputPath": "$.spec", "outputPath": "$.kata", "next": "wait" },
    { "id": "wait", "stepType": "noop", "waitFor": { "event": "kata.done", "key": "$.kata.correlationKey" }, "outputPath": "$.outcome", "next": "route" },
    { "id": "route", "stepType": "noop-route", "outcomeFrom": "$.outcome.verdict.severity", "outcomes": { "high": "escalate" }, "default": "remediate" },
    { "id": "escalate", "stepType": "record-escalation", "inputPath": "$.outcome" },
    { "id": "remediate", "stepType": "record-remediation", "inputPath": "$.outcome" }
  ]
}
```

The `route` step is a passthrough `SchemaStep` (`stepType: "noop-route"`) whose only job is to be a branch point via `outcomeFrom` — it reads `$.outcome.verdict.severity` and emits it as the outcome. (Implement `NoopRouteStep : SchemaStep<JObject, Unit>` returning `Unit.Value` with `OutputMode` left as Document but writing nothing meaningful — its branch is driven by the loader-wired `OutcomeFrom`, exactly as `LoaderBranchingTests`' branch step does.)

- [ ] **Step 2: Write the failing end-to-end test** (fake launcher, both branches)

Model on `WalkingSkeletonTests` but register the `FakeKataLauncher` via `ConfigureTestServices` (replacing `IKataLauncher`). Start the triage workflow with a seed spec; the fake publishes a `high` verdict; assert a `TriageDecision` with `Decision == "would-escalate"` lands in the store. Add a second case: fake publishes `low` → `Decision == "would-remediate"`, and assert the escalation record is ABSENT (the double-routing guard, mirroring `LoaderBranchingTests`).

```csharp
[Theory]
[InlineData("high", "would-escalate")]
[InlineData("low", "would-remediate")]
public async Task Triage_branches_on_severity_and_records_the_decision(string severity, string expectedDecision)
{
    // factory with FakeKataLauncher configured to publish { verdict: { severity, recommendedAction } }.
    // POST /instances/triage (or a dedicated start endpoint); poll to Complete.
    // Assert single TriageDecision in "triage_decisions" with Decision == expectedDecision.
}
```

- [ ] **Step 3: Run it — fails.**

- [ ] **Step 4: Implement `RecordEscalationStep` and `RecordRemediationStep`** (each a `SchemaStep<TriageVerdictIn, Unit>` that reads severity/recommendedAction from `$.outcome` and calls `ITriageDecisionStore.Save` with a fixed `Decision` label — `"would-escalate"` / `"would-remediate"` — the read-only "record, don't act" of slice 1). Implement `NoopRouteStep`.

- [ ] **Step 5: Register** all three step types (`"noop-route"`, `"record-escalation"`, `"record-remediation"`) + transients in `WorkflowsModule`; embed and load `triage-workflow.json` in `WorkflowsInitializer` (register a second definition alongside the toy).

- [ ] **Step 6: Add a start path for the triage workflow** — either extend `StartInstanceEndpoint` to take a workflow id, or add a `StartTriageEndpoint`. Keep it minimal; the test can also call `host.StartWorkflow("triage", seed)` directly via a test-only endpoint if simpler.

- [ ] **Step 7: Run it — both cases pass. Commit.**

```bash
git add service/src/Shokunin.Modules.Workflows/triage-workflow.json service/src/Shokunin.Modules.Workflows/Infrastructure/Triage/ service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs service/src/Shokunin.Modules.Workflows/WorkflowsInitializer.cs service/src/Shokunin.Modules.Workflows/Shokunin.Modules.Workflows.csproj service/tests/Shokunin.IntegrationTests/TriageWorkflowTests.cs
git commit -m "feat(service): triage workflow — launch, wait, branch on verdict, record decision"
```

---

### Task 10: Service — the real in-process kata runner (local-gated end-to-end)

The `IKataLauncher` that actually spawns the `kata` binary, reads its terminal event + exit code + `result.json`, and publishes the outcome. Automated CI cannot run a real `claude`, so CI uses a fake `kata` binary (a script that writes a canned `result.json` and exits 0); the fully-real run (real `kata` + authenticated `claude`) is a local/manual verification.

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/ResultJsonReader.cs`
- Create: `service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/InProcessKataLauncher.cs`
- Modify: `WorkflowsModule.cs` (register `InProcessKataLauncher` as the production `IKataLauncher`; add a `Kata:BinaryPath` + `Kata:Workdir` option)
- Test: `service/tests/Shokunin.IntegrationTests/InProcessKataLauncherTests.cs` (with a fake binary fixture)

**Interfaces:**
- Consumes: `IWorkflowHost`, `WorkflowsOptions` (kata binary path), `KataOutcome`.
- Produces: `InProcessKataLauncher : IKataLauncher`; `ResultJsonReader.Read(string workdir) -> JObject verdict` (reads `result.json`, or throws a defined error mapped to an `"error"` outcome).

- [ ] **Step 1: Write `ResultJsonReader` + a failing test** — reads `<workdir>/result.json` into a JObject verdict; a missing/malformed file yields a defined `error` outcome (not a hang). Test with a temp dir fixture.

- [ ] **Step 2: Implement `ResultJsonReader`. Test passes.**

- [ ] **Step 3: Write a failing `InProcessKataLauncher` test using a FAKE kata binary** — a small shell/exe fixture (checked into `service/tests/Shokunin.IntegrationTests/fixtures/fake-kata`) that writes a canned `result.json` and exits 0. `Launch` spawns it, waits for exit, reads `result.json`, publishes `KataOutcome.Build("completed", verdict)`. Drive it through the triage workflow and assert the decision lands — the same assertion as Task 9 but through the REAL launcher against the FAKE binary.

- [ ] **Step 4: Implement `InProcessKataLauncher`** — `Launch` starts a background `Task` that runs `Process.Start(binaryPath, args)`, awaits exit, maps the exit code to the outcome enum (`0→completed`, `122→budget`, `124→timeout`, `125→turnCap`, `130→cancelled`, else `error`), reads `result.json` on success, and calls `host.PublishEvent("kata.done", key, outcome)`. Lives and dies with the host (no durable queue — slice 1).

- [ ] **Step 5: Register** `InProcessKataLauncher` as the default `IKataLauncher` in `WorkflowsModule` (tests override with the fake via `ConfigureTestServices`).

- [ ] **Step 6: Document the manual real-kata run** in the test file header: how to point `Kata:BinaryPath` at a real `kata` build with an authenticated `claude` and run the triage workflow against a real triage kata that writes `result.json`. This is the thesis proof; it is a local step, not CI.

- [ ] **Step 7: Full suite green + commit.**

```bash
git add service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/ResultJsonReader.cs service/src/Shokunin.Modules.Workflows/Infrastructure/Kata/InProcessKataLauncher.cs service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs service/tests/Shokunin.IntegrationTests/InProcessKataLauncherTests.cs service/tests/Shokunin.IntegrationTests/fixtures/
git commit -m "feat(service): in-process kata runner — spawn, read result.json, publish outcome"
```

- [ ] **Step 8: Run the whole solution**

Run: `dotnet test Shokunin.sln`
Expected: PASS — all engine + service tests, including the non-negotiable race test.

---

### Task 11: ADR-0014 + spec reconciliation

Capture the settled decisions as an ADR (the repo records load-bearing decisions there), and confirm the spec matches what was built.

**Files:**
- Create: `docs/adr/0014-kata-orchestration-waitfor-shape.md`
- Modify: `docs/superpowers/specs/2026-08-19-kata-orchestration-design.md` (only if implementation diverged)

- [ ] **Step 1: Write ADR-0014** — a generic `waitFor` shape on the stock event primitive keeps the engine agent-agnostic; kata orchestration is composed (`SchemaStep` launch + `waitFor` + downstream branch), not a bespoke engine shape; verdict via a service-owned `result.json`; park-on-event over blocking; slice-1 deliberate gaps (no deadline, read-only katas, at-least-once launch). Follow the format of an existing ADR (e.g. `0012-timer-primitives-on-stock-primitives.md`).

- [ ] **Step 2: Skim the spec against the built code; fix any divergence inline.**

- [ ] **Step 3: Commit.**

```bash
git add docs/adr/0014-kata-orchestration-waitfor-shape.md docs/superpowers/specs/2026-08-19-kata-orchestration-design.md
git commit -m "docs: ADR-0014 kata orchestration waitFor shape"
```

---

## Self-Review

**Spec coverage:**
- Verdict via `result.json` → Task 10 (`ResultJsonReader`).
- Park-on-event runner (`WaitFor` + `PublishEvent`) → Tasks 2–5 (engine), 7/10 (publish).
- Engine agent-agnostic; generic `waitFor`; launch is a plain `SchemaStep` → Tasks 2, 3, 8.
- Two steps not one (crash-safety) → Task 8 launch completes; Task 3 waitFor leaf.
- Publish-before-subscribe race test (non-negotiable) → Task 4.
- Durable park + restart → Task 5.
- Slice-1 spine: read-only, record decision, branch on severity → Tasks 6, 9.
- No deadline (accepted stuck-workflow) → encoded in `EventWaitStep` (no timeout) and Global Constraints.
- ADR-0014 → Task 11.

**Placeholder scan:** The service tasks (6–10) use `...` in test bodies where the exact fixture setup is mechanical and mirrors verbatim templates already in the repo (`ToyRecordStoreTests`, `WalkingSkeletonTests`, `TimerDurabilityTests` helpers). Each such spot names the template to copy. The engine tasks (1–5) — the novel, risky work — carry full code. This is a deliberate density gradient (most detail where the risk is), not an omission.

**Type consistency:** `EventWaitStep.{EventName,EventKey,OutputPath}` are set identically by `WaitForStrategy` (Task 3) and the in-memory test (Task 2). `KataLaunchOut.CorrelationKey` written by Task 8 is read as `$.kata.correlationKey` by the `waitFor` in Task 9's JSON. `KataOutcome` shape (`{exit, verdict:{severity,recommendedAction}}`) published in Tasks 7/10 is read as `$.outcome.verdict.severity` by Task 9's `route` step. Consistent.
