# ForEach Primitive Spike Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Prove — with a permanent, hand-built-definition test mirroring `ProgrammaticBranchingTests` — that workflow-core's stock `Foreach` primitive iterates a collection selected by a JMESPath expression over the `JObject` data model, wired through the public programmatic-definition API, with no DLINQ and no fork.

**Architecture:** A hand-built `WorkflowDefinition` places a `WorkflowStep<Foreach>` (Id 0) whose `Collection` input is a `MemberMapParameter` whose *source* lambda calls `IPathBinder.Select(data, "items")` (JMESPath over the JObject) instead of a Dynamic-LINQ property expression. Its `Children` list points at a per-item probe step that reads `context.Item`; a null-matching `ValueOutcome` routes the post-loop `Next()` to an after-step. An external thread-safe sink counts item executions so the count is reliable even when `RunParallel` fans out. This is the same "prove the native mechanism before the loader depends on it" move `ProgrammaticBranchingTests` made for branching.

**Tech Stack:** .NET 10, C#, WorkflowCore 3.14.0 (stock `WorkflowCore.Primitives.Foreach`), Newtonsoft `JObject`, xUnit + FluentAssertions, in-memory persistence.

**Spec:** No separate spec doc — this plan is self-contained and derives from the DSL-port design conversation. The load-bearing facts are copied verbatim into Global Constraints so they travel with the plan. Context: ROADMAP follow-on #1 (control structures on the JSONPath/JMESPath binding model, then delete `WorkflowCore.DSL`); the conservative-port decision reuses workflow-core's primitives rather than reimplementing them, and this spike answers the one binary question that gates that whole approach.

## Global Constraints

- **Runtime:** .NET 10. `global.json` pins SDK **10.0.102**. Build and test with `dotnet test Switchyard.sln`.
- **The one hard rule:** never fork workflow-core. `Foreach` is used as the stock public `WorkflowCore.Primitives.Foreach` type, unmodified. A custom step body (the probe) is a public extension point, not a fork.
- **No DLINQ:** no `WorkflowCore.DSL`, no `System.Linq.Dynamic.Core`, no dynamic-LINQ, no quoted-string Inputs. The collection is selected by an `IPathBinder` (JMESPath/JSONPath) over the `JObject` — the same binder `SchemaStep.OutcomeFrom` already uses at runtime.
- **Data model is `JObject`** (ADR-0003), never a POCO envelope. The workflow `DataType` is `typeof(JObject)`.
- **Persistence:** in-memory only. The DLINQ/wiring question is persistence-independent; the durable-timer path (`Schedule`/`Recur`) is a *separate* proof obligation on Mongo and is explicitly out of scope here.
- **This spike is NOT throwaway.** Like `ProgrammaticBranchingTests`, it becomes a permanent regression test proving the mechanism the loader port will depend on. Keep it in the main test project, not a scratch folder.
- **The binary verdict is the deliverable.** GREEN → the loader port reuses the `Foreach` primitive with a JMESPath-delegate collection, and the conservative port is mechanical. RED (some public API rejects the non-trivial source lambda, or the hand-built container stalls) → that is the wall, found on day one; record exactly which API rejected it in the findings note. Do not weaken an assertion to force green.

### Decompiled facts (verified against `WorkflowCore.dll` 3.14.0, ilspycmd)

- `WorkflowCore.Primitives.Foreach : ContainerStepBody` has `public IEnumerable Collection { get; set; }` and `public bool RunParallel { get; set; } = true;`. On first run it does `Collection.Cast<object>().ToList()`; empty → `ExecutionResult.Next()` (no stall); otherwise `ExecutionResult.Branch(items, IteratorPersistenceData{ChildrenActive=true})`, then advances via `Next()` when `IsBranchComplete`.
- The fluent `ForEach(collection)` builds `new WorkflowStep<Foreach>()`, then `workflowStep.Inputs.Add(new MemberMapParameter(collection, (Foreach x) => x.Collection))`. `MemberMapParameter(source, target)` — source first, target second — the exact mechanism `SwitchyardDefinitionLoader.AddConstantObjectInput` already uses.
- `Do(builder)` runs the body builder then `Step.Children.Add(Step.Id + 1)`. `WorkflowStep.Children` is `public virtual List<int> Children`. A child pointer's per-item value arrives as `context.Item` (`IStepExecutionContext.Item` ← `pointer.ContextItem` ← the branched item).
- A hand-built definition advances ONLY through matching `Outcomes` (not `Children` for its own linear continuation). The genesis pointer is hardcoded to `StepId = 0`. `ExecutionResult.Next()` sets `OutcomeValue = null`; a null-matching `ValueOutcome` (`Value = _ => null`) routes it — the leaf shape `SwitchyardDefinitionLoader.BuildStep` uses for `next`.
- `IPathBinder.Select(JObject data, string? expression)` returns `JToken?`. For an array expression it returns a `JArray`, which implements `IEnumerable<JToken>` and casts to `IEnumerable`.

---

### Task 1: Sequential ForEach over a JMESPath-selected JObject array

This is the core binary answer. Everything else is a variant.

**Files:**
- Create: `src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs`

**Interfaces:**
- Consumes: stock `WorkflowCore.Primitives.Foreach`; `Switchyard.Workflows.Binding.JmesPathBinder` (`IPathBinder.Select(JObject, string?)`); the same `MemberMapParameter`/`ValueOutcome` construction `ProgrammaticBranchingTests` and `SwitchyardDefinitionLoader` use.
- Produces (all in the new test file):
  - `IItemSink` with `void Record(object? item)` and `IReadOnlyList<object?> Recorded { get; }` — a thread-safe external probe (backed by a `lock`ed `List<object?>`), registered as a DI singleton so the item-execution record is reliable regardless of `RunParallel`.
  - `ListItemSink : IItemSink` — the concrete sink.
  - `ForEachItemProbe : StepBodyAsync` — DI-constructed with `IItemSink`; `RunAsync` calls `Sink.Record(context.Item)` and returns `ExecutionResult.Next()`.
  - `AfterLoopStep : StepBodyAsync` — sets a flag on the sink (`Sink.Record("__after__")`) so "the loop continued" is observable; returns `ExecutionResult.Next()`.
  - `BuildForEachDefinition(string id, IPathBinder binder, bool runParallel, string collectionExpression)` — hand-builds the 3-step definition (Foreach Id 0, probe Id 1, after Id 2).
  - `AddConstantObjectInput(WorkflowStep, Type, string, object)` — the loader's proven 8-line constant-Input helper, copied local so the test is self-contained.

- [ ] **Step 1: Write the failing test**

```csharp
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class ProgrammaticForEachTests
{
    [Fact]
    public async Task Sequential_foreach_runs_body_once_per_jmespath_item_then_continues()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<ForEachItemProbe>();
        services.AddTransient<AfterLoopStep>();

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var binder = new JmesPathBinder();

        var id = "programmatic-foreach-sequential";
        registry.RegisterWorkflow(BuildForEachDefinition(id, binder, runParallel: false, collectionExpression: "items"));

        host.Start();
        try
        {
            var data = new JObject { ["items"] = new JArray("a", "b", "c") };
            var workflowId = await host.StartWorkflow(id, data);
            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Should().HaveCount(4);                    // 3 items + the after-marker
            sink.Recorded.Take(3).Select(t => t?.ToString())
                .Should().Equal("a", "b", "c");                    // correct context.Item per iteration, in order
            sink.Recorded[3].Should().Be("__after__");             // the loop continued past
        }
        finally
        {
            host.Stop();
        }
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
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }
}
```

(Add `using System.Linq;` for `Take`/`Select`/`Equal`.)

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Switchyard.sln --filter Sequential_foreach_runs_body_once_per_jmespath_item_then_continues`
Expected: FAIL — does not compile: `IItemSink`, `ListItemSink`, `ForEachItemProbe`, `AfterLoopStep`, `BuildForEachDefinition` are undefined.

- [ ] **Step 3: Write minimal implementation**

Append to the same file:

```csharp
public interface IItemSink
{
    void Record(object? item);
    IReadOnlyList<object?> Recorded { get; }
}

public sealed class ListItemSink : IItemSink
{
    private readonly object _gate = new();
    private readonly List<object?> _items = new();
    public void Record(object? item) { lock (_gate) { _items.Add(item); } }
    public IReadOnlyList<object?> Recorded { get { lock (_gate) { return _items.ToArray(); } } }
}

public sealed class ForEachItemProbe : StepBodyAsync
{
    private readonly IItemSink _sink;
    public ForEachItemProbe(IItemSink sink) => _sink = sink;
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        _sink.Record(context.Item);                 // the per-item JToken from Foreach's Branch
        return Task.FromResult(ExecutionResult.Next());
    }
}

public sealed class AfterLoopStep : StepBodyAsync
{
    private readonly IItemSink _sink;
    public AfterLoopStep(IItemSink sink) => _sink = sink;
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        _sink.Record("__after__");
        return Task.FromResult(ExecutionResult.Next());
    }
}

public partial class ProgrammaticForEachTests
{
    // The NOVEL wiring under test: Foreach.Collection sourced from a JMESPath Select over the JObject,
    // NOT a Dynamic-LINQ property expression. If any public API rejects this multi-node source lambda,
    // THIS is the wall — record which call threw in the findings note.
    private static WorkflowDefinition BuildForEachDefinition(
        string id, IPathBinder binder, bool runParallel, string collectionExpression)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var foreachStep = new WorkflowStep<Foreach> { Id = 0, Name = "ForEach", ExternalId = "ForEach" };

        // Collection source: (object data) => (IEnumerable)binder.Select((JObject)data, "items")
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(collectionExpression, typeof(string)));
        var collectionSource = Expression.Lambda(Expression.Convert(selectCall, typeof(IEnumerable)), dataParam);
        var collectionTarget = (Expression<Func<Foreach, IEnumerable>>)(x => x.Collection);
        foreachStep.Inputs.Add(new MemberMapParameter(collectionSource, collectionTarget));

        AddConstantObjectInput(foreachStep, typeof(Foreach), nameof(Foreach.RunParallel), runParallel);

        foreachStep.Children.Add(1);                          // body's first step id (the probe)
        foreachStep.Outcomes.Add(new ValueOutcome            // post-loop Next() -> after-step (leaf shape)
        {
            Value = (Expression<Func<object, object>>)(_ => null!),
            NextStep = 2,
            ExternalNextStepId = "After",
        });

        var probe = new WorkflowStep<ForEachItemProbe> { Id = 1, Name = "Probe", ExternalId = "Probe" };
        var after = new WorkflowStep<AfterLoopStep> { Id = 2, Name = "After", ExternalId = "After" };

        definition.Steps.Add(foreachStep);
        definition.Steps.Add(probe);
        definition.Steps.Add(after);
        return definition;
    }

    private static void AddConstantObjectInput(WorkflowStep step, Type bodyType, string propertyName, object value)
    {
        var property = bodyType.GetProperty(propertyName)!;
        var stepParam = Expression.Parameter(bodyType, "step");
        var target = Expression.Lambda(Expression.Property(stepParam, property), stepParam);
        var dataParam = Expression.Parameter(typeof(object), "data");
        var source = Expression.Lambda(Expression.Constant(value, typeof(object)), dataParam);
        step.Inputs.Add(new MemberMapParameter(source, target));
    }
}
```

Change the `public class ProgrammaticForEachTests` in Step 1 to `public partial class ProgrammaticForEachTests` so the helpers can live in a second `partial` block.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test Switchyard.sln --filter Sequential_foreach_runs_body_once_per_jmespath_item_then_continues`
Expected: PASS — 3 recorded items `a,b,c` in order, plus `__after__`, workflow `Complete`.
**If it does NOT pass:** this is the spike's finding, not a bug to paper over. Capture the exact failure — a compile/`ArgumentException` from `MemberMapParameter` on the multi-node source lambda, a runtime cast failure, or a stall (`Runnable` forever) — and stop; Task 4 records it as the wall.

- [ ] **Step 5: Commit**

```bash
git add src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs
git commit -m "test: prove Foreach primitive iterates a JMESPath-selected JObject array (sequential)"
```

---

### Task 2: Parallel ForEach + JObject concurrent-mutation finding

Proves the fan-out flavor works and isolates the "join-into-JObject" hazard: the external sink counts reliably; a *separate* assertion probes whether concurrent children mutating the shared `JObject` is safe.

**Files:**
- Modify: `src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs`

**Interfaces:**
- Consumes: everything from Task 1.
- Produces: `JObjectMutatingProbe : StepBodyAsync` — DI-constructed with `IItemSink`; records `context.Item` to the sink AND appends the item to a `seen` `JArray` on `context.Workflow.Data` (the deliberately race-prone operation). A second `BuildForEachDefinition` overload accepts the probe step type via a generic parameter, or duplicate the builder for this body type.

- [ ] **Step 1: Write the failing test**

```csharp
[Fact]
public async Task Parallel_foreach_runs_every_item_and_reveals_jobject_mutation_behavior()
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
    var sink = new ListItemSink();
    services.AddSingleton<IItemSink>(sink);
    services.AddTransient<JObjectMutatingProbe>();
    services.AddTransient<AfterLoopStep>();

    var provider = services.BuildServiceProvider();
    var host = provider.GetRequiredService<IWorkflowHost>();
    var registry = provider.GetRequiredService<IWorkflowRegistry>();
    var persistence = provider.GetRequiredService<IPersistenceProvider>();

    var id = "programmatic-foreach-parallel";
    registry.RegisterWorkflow(
        BuildForEachDefinition<JObjectMutatingProbe>(id, new JmesPathBinder(), runParallel: true, "items"));

    host.Start();
    try
    {
        var data = new JObject { ["items"] = new JArray("a", "b", "c", "d", "e"), ["seen"] = new JArray() };
        var workflowId = await host.StartWorkflow(id, data);
        var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(15));

        instance.Status.Should().Be(WorkflowStatus.Complete);
        // Reliable, external, thread-safe: every item's body ran exactly once regardless of fan-out.
        sink.Recorded.Where(x => x as string != "__after__").Should().HaveCount(5);
        // Finding (NOT a correctness gate): record how many writes survived the shared-JObject race.
        var seen = ((JObject)instance.Data)["seen"]!.Value<JArray>()!;
        System.Console.WriteLine($"[spike] parallel JObject 'seen' survivors: {seen.Count}/5");
    }
    finally
    {
        host.Stop();
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Switchyard.sln --filter Parallel_foreach_runs_every_item_and_reveals_jobject_mutation_behavior`
Expected: FAIL — `JObjectMutatingProbe` and the generic `BuildForEachDefinition<TProbe>` overload are undefined.

- [ ] **Step 3: Write minimal implementation**

```csharp
public sealed class JObjectMutatingProbe : StepBodyAsync
{
    private readonly IItemSink _sink;
    public JObjectMutatingProbe(IItemSink sink) => _sink = sink;
    public override Task<ExecutionResult> RunAsync(IStepExecutionContext context)
    {
        _sink.Record(context.Item);
        var data = (JObject)context.Workflow.Data;
        ((JArray)data["seen"]!).Add(context.Item is JToken t ? t.DeepClone() : new JValue(context.Item));
        return Task.FromResult(ExecutionResult.Next());
    }
}
```

Generalize the builder so the body step type is a type parameter (replace `WorkflowStep<ForEachItemProbe>` with `typeof(WorkflowStep<>).MakeGenericType(typeof(TProbe))` via `Activator.CreateInstance`, mirroring `SwitchyardDefinitionLoader.BuildStep`):

```csharp
private static WorkflowDefinition BuildForEachDefinition<TProbe>(
    string id, IPathBinder binder, bool runParallel, string collectionExpression) where TProbe : IStepBody
{
    // identical to Task 1's BuildForEachDefinition, except the probe step is:
    var probeType = typeof(WorkflowStep<>).MakeGenericType(typeof(TProbe));
    var probe = (WorkflowStep)Activator.CreateInstance(probeType)!;
    probe.Id = 1; probe.Name = "Probe"; probe.ExternalId = "Probe";
    // ...rest unchanged...
}
```

Have Task 1's non-generic `BuildForEachDefinition` delegate to `BuildForEachDefinition<ForEachItemProbe>` to keep one implementation.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test Switchyard.sln --filter Parallel_foreach_runs_every_item_and_reveals_jobject_mutation_behavior`
Expected: PASS on the count assertion (5 external records). Note the printed `seen` survivor count — `5` means concurrent `JObject` writes happened to survive here; `<5` demonstrates the race. Either way the count assertion holds; the survivor line is a recorded finding, not a gate.

- [ ] **Step 5: Commit**

```bash
git add src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs
git commit -m "test: parallel Foreach runs every item; surface shared-JObject mutation behavior"
```

---

### Task 3: Empty and single-element collections do not stall

The `Foreach` primitive special-cases empty (→ `Next()`) and single-element; prove neither stalls a *hand-built* definition and both continue to the after-step.

**Files:**
- Modify: `src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs`

**Interfaces:**
- Consumes: everything from Task 1.

- [ ] **Step 1: Write the failing test**

```csharp
[Theory]
[InlineData(new string[0], 0)]
[InlineData(new[] { "only" }, 1)]
public async Task Foreach_handles_empty_and_single_element_without_stalling(string[] items, int expectedItemRuns)
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
    var sink = new ListItemSink();
    services.AddSingleton<IItemSink>(sink);
    services.AddTransient<ForEachItemProbe>();
    services.AddTransient<AfterLoopStep>();

    var provider = services.BuildServiceProvider();
    var host = provider.GetRequiredService<IWorkflowHost>();
    var registry = provider.GetRequiredService<IWorkflowRegistry>();
    var persistence = provider.GetRequiredService<IPersistenceProvider>();

    var id = $"programmatic-foreach-edge-{items.Length}";
    registry.RegisterWorkflow(BuildForEachDefinition(id, new JmesPathBinder(), runParallel: false, "items"));

    host.Start();
    try
    {
        var data = new JObject { ["items"] = new JArray(items.Cast<object>().ToArray()) };
        var workflowId = await host.StartWorkflow(id, data);
        var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

        instance.Status.Should().Be(WorkflowStatus.Complete);                 // never stalls at Runnable
        sink.Recorded.Where(x => x as string != "__after__").Should().HaveCount(expectedItemRuns);
        sink.Recorded.Should().Contain("__after__");                          // continued past the loop in both cases
    }
    finally
    {
        host.Stop();
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Switchyard.sln --filter Foreach_handles_empty_and_single_element_without_stalling`
Expected: FAIL first run only if a real stall/behavior gap exists; if Tasks 1–2 are green this may pass immediately. If it passes on first run, that is a valid outcome for an edge-confirmation test — note it and proceed. (This task has no new production code; it is a behavioral boundary check on the mechanism proven in Task 1.)

- [ ] **Step 3: (No new implementation)**

If the empty case stalls (`Runnable` until timeout), that is a finding: the hand-built container's empty-collection `Next()` did not route through the null-matching `ValueOutcome`. Record it in Task 4 and investigate whether the after-step outcome needs a different shape for the empty path — do not loosen the `Complete` assertion.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test Switchyard.sln --filter Foreach_handles_empty_and_single_element_without_stalling`
Expected: PASS — empty → 0 item runs + after-step + `Complete`; single → 1 item run + after-step + `Complete`.

- [ ] **Step 5: Commit**

```bash
git add src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs
git commit -m "test: hand-built Foreach handles empty and single-element collections without stalling"
```

---

### Task 4: Findings note — the binary verdict

**Files:**
- Create: `docs/spikes/2026-08-15-foreach-primitive.md`

- [ ] **Step 1: Write the findings note**

A short markdown note (no hard wraps, US English, Mermaid for any diagram) recording:
- **Verdict: GREEN or WALL.** GREEN = the stock `Foreach` primitive iterates a JMESPath-selected `JObject` array through the public programmatic-definition API, no DLINQ, no fork — so the loader port reuses the primitive and the conservative port (`If`/`While`/`ForEach`/`Parallel`) is mechanical. WALL = name the exact public API that rejected the JMESPath source lambda (which call, which exception), because that is the surface-the-wall moment ADR-0002's no-fork rule turns on.
- **The collection-source mechanism** that worked (or failed): `MemberMapParameter` with a source lambda calling `IPathBinder.Select` — the same binder `SchemaStep.OutcomeFrom` uses, confirming ADR-0005's no-LINQ bet extends cleanly to control-flow inputs.
- **The parallel / shared-JObject finding** from Task 2: the external-sink count is authoritative (every item ran once); the `seen` survivor count is the evidence for whether concurrent children can safely mutate one `JObject`. State plainly: **fan-out correctness of item execution is the primitive's job; safe concurrent mutation of the shared `JObject` is NOT guaranteed** — a real workflow that writes per-item results under `RunParallel` needs per-item output isolation or a downstream merge, exactly as the design memory notes for the fan-out/join risk.
- **Scope boundary:** this spike does NOT cover the `Schedule`/`Recur` durable-timer path — that is the second proof obligation, on Mongo, tracked separately.
- **Implication for the port:** if GREEN, the next step is the `ForEach` loader port (JSON `foreach` → this hand-built shape), then `If`/`While`/`Parallel` reuse the same substrate; then `Delay`/`Schedule`/`Recur`; then delete `WorkflowCore.DSL`.

- [ ] **Step 2: Commit**

```bash
git add docs/spikes/2026-08-15-foreach-primitive.md
git commit -m "docs: record ForEach primitive spike verdict and implications for the DSL port"
```

---

## Self-Review

- **Spec coverage:** the binary question (JMESPath-delegate collection over `JObject`, public API, no DLINQ/fork) is Task 1; the fan-out/join-into-`JObject` risk is Task 2; the container's no-stall boundary behavior is Task 3; the verdict and port implication are Task 4. `Schedule`/`Recur` durable-timer path is explicitly declared out of scope (second proof obligation) rather than silently dropped.
- **Placeholder scan:** no TBDs; every code step carries real, decompilation-grounded code. The one genuine unknown — whether `MemberMapParameter` accepts the multi-node JMESPath source lambda — is written as a concrete attempt whose RED-run outcome IS the spike's finding, not a placeholder.
- **Type consistency:** `IItemSink.Record(object?)`/`Recorded`, `ListItemSink`, `ForEachItemProbe`/`JObjectMutatingProbe`/`AfterLoopStep`, `BuildForEachDefinition`(+`<TProbe>` overload), and `AddConstantObjectInput` are used identically across Tasks 1–3. `Foreach.Collection`/`Foreach.RunParallel`, `WorkflowStep.Children` (`List<int>`), `ValueOutcome.Value/NextStep/ExternalNextStepId`, and `IPathBinder.Select(JObject, string?)` match the decompiled/verified signatures in Global Constraints.
- **No-fork check:** `Foreach` is the stock primitive; the probe/sink/after types are public-extension step bodies; construction is entirely via public model types (`WorkflowStep<>`, `MemberMapParameter`, `ValueOutcome`) — the same set `SwitchyardDefinitionLoader` and `ProgrammaticBranchingTests` already use.
