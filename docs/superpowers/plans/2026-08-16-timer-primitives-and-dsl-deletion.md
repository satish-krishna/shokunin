# Timer Primitives + DSL Deletion Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Port `delay`/`recur`/`schedule` timer primitives onto the JSON binding model, prove durability across a Mongo host restart, then delete the `WorkflowCore.DSL` package.

**Architecture:** Each primitive is one `IStepShapeStrategy` on a stock `WorkflowCore.Primitives.*` step body, inserted before the always-true `SchemaStepStrategy` fallback — the orchestrator loops stay byte-unchanged (the open/closed pattern the merged `if`/`while`/`parallel` ports proved). Intervals are a single JSON field resolved literal-or-binder-path by `TimeSpan.TryParse`. `schedule` is gated behind a fan-out proof with a defer fallback.

**Tech Stack:** .NET 10, workflow-core 3.14.0 (unmodified), Newtonsoft `JObject` data, xUnit + FluentAssertions + EphemeralMongo.

**Spec:** `docs/superpowers/specs/2026-08-16-timer-primitives-and-dsl-deletion-design.md` (read it — this plan argues from it).

## Global Constraints

- .NET 10; `global.json` pins SDK **10.0.102**. Build/test with `dotnet test Switchyard.sln`.
- **Never fork workflow-core.** Every customization goes through public extension points.
- New strategies MUST be inserted BEFORE `SchemaStepStrategy` (the always-true fallback) in `SwitchyardDefinitionLoader._strategies`, or they never run.
- Tests assert **observable behavior** (persisted `Data`, `WorkflowStatus`), never internal counters. A parked timer's `Status` is `Runnable` (there is no `Sleeping` status) — observe "parked" via `Data` content, never a status enum.
- All markdown: US English, no hard word wraps (one line per paragraph). Code comments: US English.
- `main` is protection-locked; land via PR. Work on branch `feat/timer-primitives` (branch from `main`).
- Interval failure (unparseable / absent / negative) → **Terminate**, never retry (ADR-0009).
- Mongo test project ships `xunit.runner.json` serializing collections — do NOT remove or edit it.

**Reference files to read before starting (exact patterns live here):**
- `src/Switchyard.Workflows/Loading/Shapes/IfStrategy.cs` — the strategy template (`Handles`/`ChildSteps`/`ValidateDefinition`/`Build`, `PredicateCondition` wiring, null-match `ValueOutcome` for `next`, body build).
- `src/Switchyard.Workflows/Loading/Shapes/ForeachStrategy.cs` — the body-build call for `OutputMode.Discarded` side-effect-only bodies.
- `src/Switchyard.Workflows/Loading/Shapes/ParallelStrategy.cs` — the `WorkflowStep<Sequence>` fan-out wiring (for `schedule`, Task 7-8).
- `src/Switchyard.Workflows/Loading/SchemaStepBuilder.cs` — `BuildStep(...)` signature used to build body steps.
- `src/Switchyard.Workflows/Loading/PredicateCondition.cs` — `BuildSource(...)`/`ToBool(...)`, the JMESPath-to-bool mechanism `recur.until` reuses.
- `src/Switchyard.Workflows/Loading/StepInputs.cs` — `AddConstantObjectInput(...)` for constant (literal) inputs.
- `src/Switchyard.Workflows.Tests/SpikeTimerPrimitivesTests.cs` — the VERIFIED wiring for `Delay`/`Recur`/`Schedule` and the Mongo restart harness. This is your proven reference; the permanent tests are built from it.
- `src/Switchyard.Workflows.Tests/LoaderIfTests.cs`, `LoaderForeachTests.cs`, `LoaderForeachValidationTests.cs` — loader/validation test patterns.

---

## Task 0: Branch

- [ ] **Step 1: Create the feature branch from main**

```bash
git checkout main && git checkout -b feat/timer-primitives
```

Bring the spike file across for reference (it was committed on `spike/timer-primitives`):

```bash
git checkout spike/timer-primitives -- src/Switchyard.Workflows.Tests/SpikeTimerPrimitivesTests.cs docs/superpowers/specs/2026-08-16-timer-primitives-and-dsl-deletion-design.md docs/superpowers/plans/2026-08-16-timer-primitives-and-dsl-deletion.md
git add -A && git commit -m "chore: carry timer spike + design/plan onto feature branch"
```

---

## Task 1: Parsed model — timer fields on `StepDefinition`

**Files:**
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinition.cs`
- Test: `src/Switchyard.Workflows.Tests/TimerDefinitionParsingTests.cs` (create)

**Interfaces:**
- Produces: `StepDefinition.Delay` (`string?`), `StepDefinition.Schedule` (`string?`), `StepDefinition.Recur` (`RecurDefinition?`); `RecurDefinition` with `Every` (`string?`), `Until` (`string?`).

- [ ] **Step 1: Write the failing test**

Create `src/Switchyard.Workflows.Tests/TimerDefinitionParsingTests.cs`:

```csharp
using FluentAssertions;
using Newtonsoft.Json;
using Switchyard.Workflows.Loading;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class TimerDefinitionParsingTests
{
    [Fact]
    public void Parses_delay_schedule_and_recur_fields()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:05:00", "next": "s" },
            { "id": "s", "stepType": "noop", "schedule": "01:00:00", "do": [ { "id": "b1", "stepType": "noop" } ] },
            { "id": "r", "stepType": "noop", "recur": { "every": "00:01:00", "until": "$.done" }, "do": [ { "id": "b2", "stepType": "noop" } ] }
          ]
        }
        """;

        var def = JsonConvert.DeserializeObject<SwitchyardDefinition>(json)!;

        def.Steps[0].Delay.Should().Be("00:05:00");
        def.Steps[1].Schedule.Should().Be("01:00:00");
        def.Steps[2].Recur.Should().NotBeNull();
        def.Steps[2].Recur!.Every.Should().Be("00:01:00");
        def.Steps[2].Recur!.Until.Should().Be("$.done");
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~TimerDefinitionParsingTests"`
Expected: FAIL to compile — `Delay`/`Schedule`/`Recur`/`RecurDefinition` do not exist.

- [ ] **Step 3: Add the fields**

In `SwitchyardDefinition.cs`, add to `StepDefinition` (after the `Branches` property):

```csharp
    /// <summary>DELAY SHAPE. Pause interval as a literal TimeSpan (e.g. "00:05:00") OR a binder path
    /// (in the workflow's inputLanguage) resolving to one at runtime. Presence makes this a leaf
    /// `delay` step; it may carry <see cref="Next"/> but must not carry <see cref="Do"/> or
    /// <see cref="Outcomes"/>/<see cref="OutcomeFrom"/>.</summary>
    [JsonProperty("delay")]
    public string? Delay { get; set; }

    /// <summary>SCHEDULE SHAPE. Deferred-block interval (literal-or-path, like <see cref="Delay"/>).
    /// Presence makes this a `schedule` container: the <see cref="Do"/> block runs detached after the
    /// interval while the main flow continues past this step (fire-and-forget).</summary>
    [JsonProperty("schedule")]
    public string? Schedule { get; set; }

    /// <summary>RECUR SHAPE. Presence makes this a `recur` container: the <see cref="Do"/> block runs
    /// every <see cref="RecurDefinition.Every"/> until <see cref="RecurDefinition.Until"/> resolves
    /// true.</summary>
    [JsonProperty("recur")]
    public RecurDefinition? Recur { get; set; }
```

Add the `RecurDefinition` class at the end of the file (alongside `OnErrorDefinition`):

```csharp
/// <summary>The parsed `recur` object: an interval and a stop predicate.</summary>
public class RecurDefinition
{
    /// <summary>Iteration interval — a literal TimeSpan OR a binder path (workflow inputLanguage).</summary>
    [JsonProperty("every")]
    public string? Every { get; set; }

    /// <summary>Stop predicate: a binder path (workflow inputLanguage) that MUST resolve to a JSON
    /// boolean on every evaluation, INCLUDING the first (before the body runs once). Recur stops when
    /// it is true. Always a path — a stop condition is inherently a predicate.</summary>
    [JsonProperty("until")]
    public string? Until { get; set; }
}
```

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~TimerDefinitionParsingTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/Switchyard.Workflows/Loading/SwitchyardDefinition.cs src/Switchyard.Workflows.Tests/TimerDefinitionParsingTests.cs
git commit -m "feat: parse delay/schedule/recur step fields"
```

---

## Task 2: `IntervalBinding` — literal-or-path resolver with terminate guard

**Files:**
- Create: `src/Switchyard.Workflows/Loading/IntervalBinding.cs`
- Test: `src/Switchyard.Workflows.Tests/IntervalBindingTests.cs` (create)

**Interfaces:**
- Consumes: `IPathBinder` (`Binding` namespace), `StepInputs.AddConstantObjectInput`, `WorkflowStep`.
- Produces:
  - `IntervalBinding.ToTimeSpan(JToken? token, string workflowId, string stepId, string expr) : TimeSpan` — throws `InvalidOperationException` on null / non-duration / negative.
  - `IntervalBinding.AddInterval<TStepBody>(WorkflowStep step, string propertyName, string rawValue, IPathBinder binder, string workflowId, string stepId)` — literal (constant, load-time non-negative check) or path (runtime delegate). `propertyName` is the primitive's `TimeSpan` property (`Period` / `Interval`).

- [ ] **Step 1: Write the failing test**

Create `src/Switchyard.Workflows.Tests/IntervalBindingTests.cs`:

```csharp
using System;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Loading;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class IntervalBindingTests
{
    [Fact]
    public void ToTimeSpan_parses_a_valid_duration_token()
    {
        var token = JToken.FromObject("00:00:30");
        IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x").Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ToTimeSpan_throws_on_null_token()
    {
        var act = () => IntervalBinding.ToTimeSpan(null, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*resolved*");
    }

    [Fact]
    public void ToTimeSpan_throws_on_non_duration_token()
    {
        var token = JToken.FromObject("not-a-duration");
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ToTimeSpan_throws_on_negative_duration()
    {
        var token = JToken.FromObject("-00:05:00");
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*negative*");
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~IntervalBindingTests"`
Expected: FAIL to compile — `IntervalBinding` does not exist.

- [ ] **Step 3: Write `IntervalBinding`**

Create `src/Switchyard.Workflows/Loading/IntervalBinding.cs`. Mirror `PredicateCondition` for the runtime-delegate half — open `PredicateCondition.cs` and match how it builds the `Expression<Func<object, T>>` source over `binder.Select`. Model the literal half on `StepInputs.AddConstantObjectInput`.

```csharp
using System;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Wires a timer primitive's TimeSpan interval property from a JSON string that is EITHER a literal
/// TimeSpan (parsed and range-checked at load) OR a binder path resolved at runtime. The runtime
/// path mirrors <see cref="PredicateCondition"/>: a bad resolution throws, and the timer step's
/// <c>ErrorBehavior=Terminate</c> turns that throw into a workflow termination (never a retry).
/// </summary>
internal static class IntervalBinding
{
    /// <summary>Coerces a resolved token to a non-negative TimeSpan, throwing (=> Terminate) otherwise.</summary>
    public static TimeSpan ToTimeSpan(JToken? token, string workflowId, string stepId, string expr)
    {
        if (token is null || token.Type == JTokenType.Null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to no match (null). " +
                "A timer interval must resolve to a TimeSpan.");
        }

        var raw = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
        if (!TimeSpan.TryParse(raw, out var span))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to '{raw}', " +
                "which is not a parseable TimeSpan.");
        }

        if (span < TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': step '{stepId}' interval '{expr}' resolved to a negative " +
                $"TimeSpan ('{raw}'). A timer interval must be non-negative.");
        }

        return span;
    }

    /// <summary>
    /// Adds the interval Input onto <paramref name="step"/>. Literal (TryParse succeeds) => a constant
    /// Input, with a load-time non-negative check. Otherwise => a runtime binder delegate that resolves
    /// <paramref name="rawValue"/> as a path and coerces via <see cref="ToTimeSpan"/>.
    /// </summary>
    public static void AddInterval<TStepBody>(
        WorkflowStep step, string propertyName, string rawValue,
        IPathBinder binder, string workflowId, string stepId)
    {
        if (TimeSpan.TryParse(rawValue, out var literal))
        {
            if (literal < TimeSpan.Zero)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': step '{stepId}' interval '{rawValue}' is a negative TimeSpan. " +
                    "A timer interval must be non-negative.");
            }

            StepInputs.AddConstantObjectInput(step, typeof(TStepBody), propertyName, literal);
            return;
        }

        // Path form: (object data) => IntervalBinding.ToTimeSpan(binder.Select((JObject)data, expr), ...)
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder),
            typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(rawValue, typeof(string)));
        var toTimeSpanCall = Expression.Call(
            typeof(IntervalBinding).GetMethod(nameof(ToTimeSpan))!,
            selectCall,
            Expression.Constant(workflowId), Expression.Constant(stepId), Expression.Constant(rawValue));
        var source = Expression.Lambda(toTimeSpanCall, dataParam);

        var stepParam = Expression.Parameter(typeof(TStepBody), "s");
        var target = Expression.Lambda(
            Expression.Property(stepParam, propertyName), stepParam);

        step.Inputs.Add(new MemberMapParameter(source, target));
    }
}
```

> Note: if `PredicateCondition.BuildSource` exposes a reusable helper for the `binder.Select` expression, prefer calling it over re-hand-rolling the expression tree. Read `PredicateCondition.cs` first and match its exact shape.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~IntervalBindingTests"`
Expected: PASS (4 tests).

- [ ] **Step 5: Commit**

```bash
git add src/Switchyard.Workflows/Loading/IntervalBinding.cs src/Switchyard.Workflows.Tests/IntervalBindingTests.cs
git commit -m "feat: IntervalBinding literal-or-path resolver with terminate guard"
```

---

## Task 3: `DelayStrategy` — leaf pause

**Files:**
- Create: `src/Switchyard.Workflows/Loading/Shapes/DelayStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (register in `_strategies`)
- Test: `src/Switchyard.Workflows.Tests/LoaderDelayTests.cs` (create)

**Interfaces:**
- Consumes: `IStepShapeStrategy`, `LoadContext` (`ctx.Binder`, `ctx.WorkflowId`, `ctx.IdsByStringId`, `ctx.Definition`), `IntervalBinding.AddInterval`, `WorkflowCore.Primitives.Delay`.
- Produces: a `WorkflowStep<Delay>` with `Period` wired and a null-match `ValueOutcome` for `next`.

- [ ] **Step 1: Write the failing tests**

Create `src/Switchyard.Workflows.Tests/LoaderDelayTests.cs`. Model host/registration on `LoaderIfTests.cs` (read it for `BuildHost`, the registries, and the JSON-load flow). Two tests: a load-shape test and an in-process behavioral completion test.

```csharp
using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Loading;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class LoaderDelayTests
{
    [Fact]
    public void Delay_with_outcomes_is_rejected_at_load()
    {
        const string json = """
        {
          "id": "wf-delay-branch", "version": 1,
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:00:01",
              "outcomes": { "a": "x" }, "outcomeFrom": "$.k" },
            { "id": "x", "stepType": "noop" }
          ]
        }
        """;
        // Build a loader the same way LoaderIfTests does (a NoopStep registered as "noop").
        var loader = TimerTestHarness.BuildLoader();
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*not a branch*");
    }

    [Fact]
    public void Delay_with_a_do_body_is_rejected_at_load()
    {
        const string json = """
        {
          "id": "wf-delay-do", "version": 1,
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:00:01",
              "do": [ { "id": "b", "stepType": "noop" } ] }
          ]
        }
        """;
        var loader = TimerTestHarness.BuildLoader();
        var act = () => loader.Load(json);
        act.Should().Throw<InvalidOperationException>();
    }
}
```

Create the shared harness `src/Switchyard.Workflows.Tests/TimerTestHarness.cs` — a `NoopStep` and a `BuildLoader()`/`BuildInMemoryHost()` pulled from the patterns in `LoaderIfTests.cs`/`LoaderLeafTests.cs` (read those and lift the DI wiring: `BinderRegistry`, `StepTypeRegistry` mapping `"noop"` → `NoopStep`, the `SwitchyardDefinitionLoader` construction). Keep it minimal; it is reused by Tasks 3/5/8.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Loading;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Switchyard.Workflows.Tests;

public class NoopStep : StepBody // if SchemaStep is the required base, mirror the base LoaderIfTests uses
{
    public override ExecutionResult Run(IStepExecutionContext context) => ExecutionResult.Next();
}

public static class TimerTestHarness
{
    // Build a SwitchyardDefinitionLoader with "noop" -> NoopStep, exactly as LoaderIfTests wires it.
    public static SwitchyardDefinitionLoader BuildLoader() { /* mirror LoaderIfTests; read it */ throw new System.NotImplementedException(); }
}
```

> The harness stubs above are a starting point — the executor MUST read `LoaderIfTests.cs` and replicate its exact loader construction (step base type, registries, constructor arguments). Do not invent an API; copy the working one.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderDelayTests"`
Expected: FAIL — `delay` is not yet handled (no rejection thrown, or harness incomplete).

- [ ] **Step 3: Write `DelayStrategy`**

Create `src/Switchyard.Workflows/Loading/Shapes/DelayStrategy.cs`. Mirror `IfStrategy` structure exactly; use `WorkflowStep<Delay>`, wire `Period` via `IntervalBinding.AddInterval<Delay>(...)`, add the null-match `ValueOutcome` for `next` (copy the `ValueOutcome` block verbatim from `IfStrategy.Build`). Validation: reject `outcomes`/`outcomeFrom`/`default` ("a timer is not a branch point") and reject `do`.

```csharp
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

internal sealed class DelayStrategy : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Delay is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) => Enumerable.Empty<StepDefinition>();

    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Delay is not null)
                ValidateDelayShape(s, ctx.WorkflowId);
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateDelayShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<Delay>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
            ErrorBehavior = WorkflowErrorHandling.Terminate,
        };

        IntervalBinding.AddInterval<Delay>(container, nameof(Delay.Period), step.Delay!, ctx.Binder, ctx.WorkflowId, step.Id);

        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
                throw new System.InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': delay step '{step.Id}' declares next '{step.Next}', which does not match any step id.");

            container.Outcomes.Add(new ValueOutcome
            {
                Value = (Expression<System.Func<object, object>>)(_ => null!),
                NextStep = nextIntId,
                ExternalNextStepId = step.Next,
            });
        }

        ctx.Definition.Steps.Add(container);
    }

    private static void ValidateDelayShape(StepDefinition step, string workflowId)
    {
        if (step.Outcomes is not null || step.OutcomeFrom is not null || step.Default is not null)
            throw new System.InvalidOperationException(
                $"Workflow '{workflowId}': delay step '{step.Id}' declares outcomes/outcomeFrom/default. A timer is not a branch point.");
        if (step.Do is not null)
            throw new System.InvalidOperationException(
                $"Workflow '{workflowId}': delay step '{step.Id}' declares a 'do' body. A delay is a leaf pause with no body.");
    }
}
```

- [ ] **Step 4: Register the strategy**

In `SwitchyardDefinitionLoader.cs`: construct a `DelayStrategy` field and insert it into `_strategies` immediately before `_schemaStrategy` (after `_parallelStrategy`). Follow exactly how `_ifStrategy`/`_whileStrategy` are constructed and inserted. `DelayStrategy` has no constructor dependencies.

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderDelayTests"`
Expected: PASS (2 tests).

- [ ] **Step 6: Add an in-process behavioral test (completes after the delay) + the interval-path terminate proof**

Append to `LoaderDelayTests.cs` two more tests using an in-memory host (mirror `LoaderIfTests`' behavioral tests; short delay ~1s):

```csharp
    [Fact]
    public async Task Delay_workflow_completes_after_the_interval()
    {
        // Load a { delay: "00:00:01", next: mark } workflow, run in-memory, assert Complete
        // and the post-delay marker is set. Mirror LoaderIfTests' in-memory host + WaitForCompletion.
    }

    [Fact]
    public async Task Delay_with_a_bad_path_interval_terminates()
    {
        // delay: "$.missing" over data lacking that key -> the interval delegate throws ->
        // ErrorBehavior=Terminate -> assert instance Status == Terminated (NOT Complete, NOT retrying).
    }
}
```

Fill in the bodies from the `LoaderIfTests` in-memory pattern. The second test is the ONLY proof that a throwing interval delegate is caught as Terminate (the spike used literal intervals only) — do not skip it.

- [ ] **Step 7: Run, verify pass, commit**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderDelayTests"`
Expected: PASS (4 tests). If `Delay_with_a_bad_path_interval_terminates` does NOT terminate as expected, STOP and report — the interval-path failure model needs rework before proceeding.

```bash
git add src/Switchyard.Workflows/Loading/Shapes/DelayStrategy.cs src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderDelayTests.cs src/Switchyard.Workflows.Tests/TimerTestHarness.cs
git commit -m "feat: DelayStrategy leaf timer with terminate-on-bad-interval"
```

---

## Task 4: `delay` restart-resume proof (Mongo)

**Files:**
- Create: `src/Switchyard.Workflows.Tests/TimerDurabilityTests.cs`

**Interfaces:**
- Consumes: `MongoFixture`, the two-host restart pattern from `SpikeTimerPrimitivesTests.Delay_parks_in_mongo_and_resumes_after_host_restart` (VERIFIED — lift it).

- [ ] **Step 1: Write the restart-resume test via the JSON loader**

Create `TimerDurabilityTests.cs` as an `IClassFixture<MongoFixture>`. Port the spike's `Delay_parks_in_mongo_and_resumes_after_host_restart` but drive it through the JSON loader (`loader.Load(json)` + `RegisterWorkflow`) instead of the hand-built `WorkflowDefinition`, so it exercises `DelayStrategy`. JSON: a leaf step sets `$.before`, a `delay` of 4s, a leaf sets `$.after`. Assertions identical to the spike: parked (Runnable, `after` null) before host1.Stop(); host2 completes with `after==true` and `elapsed >= 4s`.

- [ ] **Step 2: Run to verify it passes**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~TimerDurabilityTests"`
Expected: PASS [~4-5s]. This is the durable-timer proof obligation, now through the real loader.

- [ ] **Step 3: Commit**

```bash
git add src/Switchyard.Workflows.Tests/TimerDurabilityTests.cs
git commit -m "test: delay parks in Mongo and resumes across host restart (via loader)"
```

---

## Task 5: `RecurStrategy` — repeat-until

**Files:**
- Create: `src/Switchyard.Workflows/Loading/Shapes/RecurStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`
- Test: `src/Switchyard.Workflows.Tests/LoaderRecurTests.cs` (create)

**Interfaces:**
- Consumes: `WorkflowCore.Primitives.Recur`, `IntervalBinding.AddInterval`, `PredicateCondition.BuildSource`, `SchemaStepBuilder.BuildStep`, `ForeachStrategy`'s Discarded body-build call shape.
- Produces: a `WorkflowStep<Recur>` (Interval + StopCondition wired, `Children` = body head) plus side-effect-only body steps.

- [ ] **Step 1: Write the failing tests**

Create `LoaderRecurTests.cs`. Model validation tests on `LoaderForeachValidationTests.cs`. Cover: (a) missing `every` rejected; (b) missing `until` rejected; (c) empty/absent `do` rejected; (d) `recur` + `outcomes` rejected ("not a branch"); (e) a body step with `next` crossing the boundary rejected (both directions) — copy the boundary-routing assertions from `LoaderForeachValidationTests.cs`.

```csharp
using System;
using FluentAssertions;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class LoaderRecurTests
{
    [Fact]
    public void Recur_missing_until_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01" },
            "do": [ { "id": "b", "stepType": "noop" } ] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*until*");
    }

    [Fact]
    public void Recur_with_empty_do_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" }, "do": [] } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Recur_with_outcomes_is_rejected()
    {
        const string json = """
        { "id": "wf", "version": 1, "steps": [
          { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
            "do": [ { "id": "b", "stepType": "noop" } ], "outcomes": { "a": "x" }, "outcomeFrom": "$.k" },
          { "id": "x", "stepType": "noop" } ] }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*not a branch*");
    }
}
```

- [ ] **Step 2: Run to verify fail**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderRecurTests"`
Expected: FAIL — `recur` not handled.

- [ ] **Step 3: Write `RecurStrategy`**

Create `RecurStrategy.cs`. Structure per `IfStrategy`/`WhileStrategy`; body-build per `ForeachStrategy` but bind-from-`Data` (`BindsFromItem=false`) with `OutputMode.Discarded`. Read `ForeachStrategy.cs` + `SchemaStepBuilder.cs` for the exact Discarded body-build call. Wiring skeleton (fill body-build from ForeachStrategy):

```csharp
public void Build(StepDefinition step, LoadContext ctx)
{
    ValidateRecurShape(step, ctx.WorkflowId);

    var container = new WorkflowStep<Recur>
    {
        Id = ctx.IdsByStringId[step.Id], Name = step.Id, ExternalId = step.Id,
        ErrorBehavior = WorkflowErrorHandling.Terminate,
    };

    IntervalBinding.AddInterval<Recur>(container, nameof(Recur.Interval), step.Recur!.Every!, ctx.Binder, ctx.WorkflowId, step.Id);

    var stopSource = PredicateCondition.BuildSource(ctx.Binder, ctx.WorkflowId, step.Id, step.Recur!.Until!);
    container.Inputs.Add(new MemberMapParameter(stopSource, (Expression<Func<Recur, bool>>)(x => x.StopCondition)));

    var body = step.Do!;
    container.Children.Add(ctx.IdsByStringId[body[0].Id]);

    // post-loop continuation (null-match ValueOutcome for next) -- copy from IfStrategy
    // ... (same block as DelayStrategy's next wiring)

    ctx.Definition.Steps.Add(container);

    // body steps: side-effect-only, bind-from-Data, Discarded -- copy ForeachStrategy's body-build loop
    // but with BindsFromItem=false. Read ForeachStrategy.cs.
}
```

`ValidateRecurShape`: `recur.every` and `recur.until` non-null; `do` non-empty; no `outcomes`/`outcomeFrom`/`default`; body boundary fail-fast (reuse `ContainerBodyRouting` the way foreach/if/while do — read how `IfStrategy`/`ForeachStrategy` invoke it).

- [ ] **Step 4: Register in `_strategies`** (after `DelayStrategy`, before `_schemaStrategy`). `RecurStrategy` takes the same ctor deps as `IfStrategy` (`stepTypes`, `errorPolicyStore`, `schemaProvider`, `spis`) — construct it identically.

- [ ] **Step 5: Run validation tests to verify pass**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderRecurTests"`
Expected: PASS.

- [ ] **Step 6: Add an in-process iterate-and-stop behavioral test**

Append to `LoaderRecurTests.cs`: an in-memory host test mirroring the spike's `Recur_iterates_and_stops_when_stopcondition_flips`, but driven through the JSON loader. Body step increments `$.count` and sets `$.done=true` on the 3rd pass; `recur.until = "$.done"`. Seed MUST include `"done": false` (else `until` throws on first eval — the documented contract). Assert `count==3`, Complete.

- [ ] **Step 7: Run, verify, commit**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderRecurTests"`
Expected: PASS.

```bash
git add src/Switchyard.Workflows/Loading/Shapes/RecurStrategy.cs src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderRecurTests.cs
git commit -m "feat: RecurStrategy repeat-until with JMESPath StopCondition"
```

---

## Task 6: `recur` restart-resume proof (Mongo)

**Files:**
- Modify: `src/Switchyard.Workflows.Tests/TimerDurabilityTests.cs`

- [ ] **Step 1: Write the recur restart test**

Add `Recur_survives_host_restart_and_still_stops`. A `recur` every ~1s whose body increments `$.count` and sets `$.done` at count==5 (seed `count:0, done:false`). host1: start, wait until `count >= 2` (mid-loop, parked between iterations), Stop. host2: fresh host same Mongo, wait for completion, assert `count==5`, `done==true`, Complete. Proves recur's parked sleep survives process death.

- [ ] **Step 2: Run, verify pass**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~TimerDurabilityTests"`
Expected: PASS. If flaky, it is timing (poll intervals) — not substrate; `recur` shares `Delay`'s proven `Sleep`. Stabilize the poll/threshold, do not loosen the correctness assertion.

- [ ] **Step 3: Commit**

```bash
git add src/Switchyard.Workflows.Tests/TimerDurabilityTests.cs
git commit -m "test: recur survives a mid-loop host restart and still stops"
```

---

## Task 7: `schedule` fan-out GATE (proof before build)

**This task is a decision gate. Its output is GREEN → Task 8, or RED → Task 8 is SKIPPED and `schedule` is deferred (jump to Task 9, which documents the drop).**

**Files:**
- Create: `src/Switchyard.Workflows.Tests/ScheduleFanoutProofTests.cs` (throwaway-style proof, like the spike)

**Interfaces:**
- Consumes: `MongoFixture`, `ParallelStrategy`'s `WorkflowStep<Sequence>` fan-out wiring (read `ParallelStrategy.cs`), the spike's `Schedule` wiring.

- [ ] **Step 1: Write the fan-out proof (programmatic, not via loader)**

Hand-build a `WorkflowDefinition` (mirror the spike's `BuildScheduleDefinition`, but wire `schedule` as a SIBLING BRANCH so the main flow does not pass through the schedule step's outcomes). The shape to prove: a preceding step forks into two children — the main continuation AND the `WorkflowStep<Schedule>` (with its own `Do` child) — using the `WorkflowStep<Sequence>` fan-out mechanism `ParallelStrategy` uses. Two assertions:
  1. **Detached:** `$.mainContinued` becomes true well BEFORE the schedule interval elapses (the failure the spike hit — this must now pass).
  2. **Durable:** across a host stop/start (park the schedule block, kill host1, host2 resumes), `$.scheduled` fires after the interval and the instance completes.

- [ ] **Step 2: Run and ADJUDICATE**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~ScheduleFanoutProofTests"`

- **GREEN** (both assertions pass) → record the exact fan-out wiring that worked; proceed to Task 8.
- **RED** (detached semantics unattainable through the public API, or restart fails) → **STOP. Do not build `ScheduleStrategy`.** Report the finding. Proceed to Task 9 and document `schedule` as consciously-deferred. The arc still completes (delay+recur+DSL deletion).

- [ ] **Step 3: Commit the proof (either verdict)**

```bash
git add src/Switchyard.Workflows.Tests/ScheduleFanoutProofTests.cs
git commit -m "spike: schedule fan-out proof (GREEN: detached+durable | RED: deferred)"
```

---

## Task 8: `ScheduleStrategy` — fire-and-forget deferred block (ONLY IF Task 7 GREEN)

**Files:**
- Create: `src/Switchyard.Workflows/Loading/Shapes/ScheduleStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`
- Test: `src/Switchyard.Workflows.Tests/LoaderScheduleTests.cs` (create)

**Interfaces:**
- Consumes: `WorkflowCore.Primitives.Schedule`, the fan-out wiring proven in Task 7, `IntervalBinding.AddInterval`, the Discarded side-effect-only body-build.
- Produces: a `schedule` container that forks the main flow (via `next`) and the deferred block.

- [ ] **Step 1: Write the failing validation tests**

Create `LoaderScheduleTests.cs`: reject `schedule` + `outcomes` ("not a branch"); reject empty/absent `do`; reject a body step whose routing crosses the boundary. Same shapes as `LoaderRecurTests` Step 1.

- [ ] **Step 2: Run to verify fail**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderScheduleTests"`
Expected: FAIL — `schedule` not handled.

- [ ] **Step 3: Write `ScheduleStrategy`**

Create `ScheduleStrategy.cs` using the EXACT fan-out wiring proven GREEN in Task 7. Body: side-effect-only, bind-from-`Data`, `OutputMode.Discarded` (as `recur`). Interval via `IntervalBinding.AddInterval<Schedule>(container, nameof(Schedule.Interval), step.Schedule!, ...)`. `ErrorBehavior=Terminate`. Validation as `RecurStrategy` minus the `until`.

- [ ] **Step 4: Register** in `_strategies` (after `RecurStrategy`, before `_schemaStrategy`).

- [ ] **Step 5: Run validation tests, verify pass**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderScheduleTests"`
Expected: PASS.

- [ ] **Step 6: Behavioral tests (in-process detached + Mongo restart)**

Append: (a) in-memory — `$.mainContinued` set before the interval, `$.scheduled` after; (b) in `TimerDurabilityTests.cs` — `schedule` block fires after the interval across a host restart while the main flow already completed. Drive both through the JSON loader.

- [ ] **Step 7: Run, verify, commit**

Run: `dotnet test src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj --filter "FullyQualifiedName~LoaderScheduleTests|FullyQualifiedName~TimerDurabilityTests"`
Expected: PASS.

```bash
git add src/Switchyard.Workflows/Loading/Shapes/ScheduleStrategy.cs src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderScheduleTests.cs src/Switchyard.Workflows.Tests/TimerDurabilityTests.cs
git commit -m "feat: ScheduleStrategy fire-and-forget deferred block (fan-out)"
```

---

## Task 9: Delete `WorkflowCore.DSL`

**Files:**
- Modify: `src/Switchyard.Workflows.Tests/Switchyard.Workflows.Tests.csproj` (remove PackageReference + CVE comment)
- Delete: `src/Switchyard.Workflows.Tests/DslCompatTests.cs`
- Delete: `src/Switchyard.Workflows.Tests/SpikeTimerPrimitivesTests.cs` (throwaway; permanent tests now exist)
- Delete: `src/Switchyard.Workflows.Tests/ScheduleFanoutProofTests.cs` IF it was a throwaway proof superseded by Task 8's permanent tests (keep if it still adds unique coverage)
- Modify: doc-comment mentions of `WorkflowCore.DSL` in `SwitchyardDefinitionLoader.cs`, `LoaderLeafTests.cs`, `ProgrammaticBranchingTests.cs`
- Modify: `ROADMAP.md`

- [ ] **Step 1: Confirm `SelectNextStep` is still unused**

Run: `grep -rn "SelectNextStep" src/` — expected: no hits in code/tests (only prose in docs). If any real usage appears, STOP and handle before deleting.

- [ ] **Step 2: Remove the DSL package reference and its CVE comment**

In `Switchyard.Workflows.Tests.csproj`, delete the `<PackageReference Include="WorkflowCore.DSL" ... />` line and the adjacent `CVE-2024-51417` comment.

- [ ] **Step 3: Delete the DSL coexistence test and throwaway spikes**

```bash
git rm src/Switchyard.Workflows.Tests/DslCompatTests.cs src/Switchyard.Workflows.Tests/SpikeTimerPrimitivesTests.cs
```

- [ ] **Step 4: Clean the stale doc-comment mentions**

Edit the three files to drop `<see cref="WorkflowCore.DSL"/>`-style references (they will not compile once the package is gone). Rephrase to past tense ("replaces the DSL loader" prose is fine; a `see cref` to a now-absent type is not).

- [ ] **Step 5: Build to catch dangling references**

Run: `dotnet build Switchyard.sln`
Expected: SUCCESS, no unresolved `WorkflowCore.DSL` symbols.

- [ ] **Step 6: Full suite green with the DSL gone**

Run: `dotnet test Switchyard.sln`
Expected: PASS — all timer tests + the full existing suite, zero DSL dependency.

- [ ] **Step 7: Update ROADMAP**

Mark follow-on #1 done in `ROADMAP.md` (timers landed; DSL deleted). If `schedule` was deferred (Task 7 RED), record it as consciously-dropped with the fan-out finding.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat!: delete WorkflowCore.DSL — timers ported, CVE-2024-51417 removed"
```

---

## Task 10: Whole-branch review + PR

- [ ] **Step 1: Whole-branch Opus review**

Invoke the review across the entire branch diff (superpowers:requesting-code-review). The hard-won lesson: per-task reviews miss bugs at the task seams. Focus the reviewer on: the interval literal/path disambiguation and terminate path; recur/schedule body isolation (Discarded, bind-from-Data); the fan-out schedule wiring; and the restart-resume tests actually proving durability (not accidental passes).

- [ ] **Step 2: Address findings, re-run full suite**

Run: `dotnet test Switchyard.sln` — green.

- [ ] **Step 3: Open the PR**

```bash
git push -u origin feat/timer-primitives
gh pr create --title "feat: timer primitives (delay/recur/schedule) + delete WorkflowCore.DSL" --body "..."
```

Update the `dsl-port-surface` memory: arc complete, DSL deleted, schedule outcome (built or deferred).

---

## Self-Review (plan vs spec)

**Spec coverage:**
- §5.1 delay → Task 3. §5.2 recur → Task 5. §5.3 schedule + gate/fallback → Tasks 7-8. §6 interval binding → Task 2 (+ Task 3 Step 6 terminate proof). §7 body semantics → Tasks 5/8 (Discarded, bind-from-Data, boundary fail-fast). §8 validation → Tasks 3/5/8 validation steps. §9 restart-resume proof → Tasks 4/6/8. §10 DSL deletion → Task 9. §11 out-of-scope → not built (correct). §12 execution shape → Task 10 whole-branch review. §13 risks → Task 7 gate + fallback.
- Parsed-model prerequisite (not a numbered spec section but required) → Task 1.

**Placeholder scan:** The harness (`TimerTestHarness.BuildLoader`) and several behavioral-test bodies are deliberately marked "read `LoaderIfTests.cs` and replicate" rather than fabricated — the exact loader-construction and in-memory-host APIs are not reproduced from memory to avoid inventing a wrong signature. This is a pointer to a REAL working template in-repo, not a TBD; the executor copies proven code. All NEW code (fields, `IntervalBinding`, `DelayStrategy`, `RecurStrategy` skeleton, validation) is given in full.

**Type consistency:** `IntervalBinding.AddInterval<TStepBody>(WorkflowStep, string propertyName, string rawValue, IPathBinder, string, string)` used identically in Tasks 3/5/8. `RecurDefinition.Every`/`Until` consistent Task 1 ↔ Task 5. `WorkflowStep<Delay|Recur|Schedule>` with `Period`/`Interval`/`Interval`+`StopCondition` matches the spike's verified shapes. `ErrorBehavior=Terminate` on every timer step.
