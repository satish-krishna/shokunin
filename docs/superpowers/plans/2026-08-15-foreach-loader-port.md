# ForEach JSON Loader Port Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Teach `SwitchyardDefinitionLoader` to load a JSON `foreach` step into the `WorkflowStep<Foreach>` shape the spike proved green, with body steps that bind the current item as typed input and run side-effect-only.

**Architecture:** Two changes. (1) `SchemaStep<,>` gains two orthogonal properties — `BindsFromItem` (read input from `ctx.Item` instead of `ctx.Workflow.Data`) and `OutputMode` (`Document` default / `Discarded` suppresses the write / `Collected` reserved-not-implemented). (2) The loader learns a third step shape (`foreach` + `do` + `next`): it flattens nested body-step ids into the flat `WorkflowDefinition.Steps` space, builds a stock `WorkflowStep<Foreach>` container (JMESPath-delegate `Collection` from the spike, `RunParallel`, `Children=[N+1]`, null-matching post-loop `ValueOutcome`), and builds each body step as a `SchemaStep` with `BindsFromItem=true`/`OutputMode=Discarded`. Load-time validation enforces the shape.

**Tech Stack:** .NET 10, C#, WorkflowCore 3.14.0 (stock `WorkflowCore.Primitives.Foreach`), Newtonsoft `JObject`, xUnit + FluentAssertions, in-memory persistence.

**Spec:** `docs/superpowers/specs/2026-08-15-foreach-loader-port-design.md` — read it alongside this plan; the plan argues from it.

## Global Constraints

- **Never fork workflow-core.** `Foreach` is the stock `WorkflowCore.Primitives.Foreach`, unmodified. Construction is via public model types only (`WorkflowStep<>`, `MemberMapParameter`, `ValueOutcome`), the same set the loader already uses.
- **No DLINQ:** no `WorkflowCore.DSL`, no `System.Linq.Dynamic.Core`, no dynamic-LINQ, no quoted-string Inputs. The collection is selected by the workflow's `IPathBinder` (JMESPath/JSONPath), the same binder `SchemaStep.OutcomeFrom` uses.
- **Data model is `JObject`** (ADR-0003); workflow `DataType = typeof(JObject)`.
- **Persistence:** in-memory only for tests.
- **Build/test:** `dotnet test Switchyard.sln`. SDK pinned by `global.json` (10.0.102).
- **`main` is protection-locked** — land via PR. This work is on branch `feat/foreach-loader-port`.
- **v1 body steps are:** leaf-only (no `outcomes`/`outcomeFrom`, no nested `foreach`), side-effect-only (no `outputPath`), item-bound. The item must be a JObject for typed binding.
- **The existing suite stays green.** `BindsFromItem` defaults `false` and `OutputMode` defaults `Document`, so every existing `SchemaStep` behaves identically.

---

### Task 1: `SchemaStep` item-mode and `OutputMode`

The engine-core change, tested in isolation with a minimal hand-built `foreach` (constant collection — this task tests body binding, not collection selection).

**Files:**
- Create: `src/Switchyard.Workflows/Steps/SchemaStepOutputMode.cs`
- Modify: `src/Switchyard.Workflows/Steps/SchemaStep.cs`
- Test: `src/Switchyard.Workflows.Tests/SchemaStepItemModeTests.cs`

**Interfaces:**
- Produces on `SchemaStep<TInput,TOutput>`: `bool BindsFromItem { get; set; }` (default false); `SchemaStepOutputMode OutputMode { get; set; }` (default `Document`).
- Produces enum `SchemaStepOutputMode { Document, Discarded, Collected }` in namespace `Switchyard.Workflows.Steps`.
- Test-local helpers: `IItemSink { void Record(object dto); IReadOnlyList<object> Recorded { get; } }`, `ListItemSink`, `ItemDto { public string Name { get; set; } }`, `Unit` (empty record), `RecordItemStep : SchemaStep<ItemDto, Unit>`, `AddConstantObjectInput(WorkflowStep, Type, string, object)`, `BuildForeachOverConstant(...)`.

- [ ] **Step 1: Write the failing test**

```csharp
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Switchyard.Workflows.Tests;

public partial class SchemaStepItemModeTests
{
    [Fact]
    public async Task Body_step_binds_each_item_as_typed_input_and_does_not_mutate_data()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var collection = new JArray(
            new JObject { ["Name"] = "a" },
            new JObject { ["Name"] = "b" },
            new JObject { ["Name"] = "c" });
        registry.RegisterWorkflow(BuildForeachOverConstant("item-mode", collection, runParallel: false));

        host.Start();
        try
        {
            var data = new JObject { ["untouched"] = "original" };
            var wfId = await host.StartWorkflow("item-mode", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Cast<ItemDto>().Select(d => d.Name).Should().Equal("a", "b", "c");
            ((JObject)instance.Data)["untouched"]!.Value<string>().Should().Be("original");
            ((JObject)instance.Data).Properties().Select(p => p.Name).Should().Equal("untouched");
        }
        finally
        {
            host.Stop();
        }
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string id, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(id);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("never persisted");
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Switchyard.sln --filter Body_step_binds_each_item_as_typed_input_and_does_not_mutate_data`
Expected: FAIL — does not compile: `SchemaStepOutputMode`, `RecordItemStep`, `BuildForeachOverConstant`, `IItemSink`, `ListItemSink`, `ItemDto`, `Unit`, `AddConstantObjectInput` undefined; `BindsFromItem`/`OutputMode` not on `SchemaStep`.

- [ ] **Step 3: Write the enum and the `SchemaStep` change**

Create `SchemaStepOutputMode.cs`:

```csharp
namespace Switchyard.Workflows.Steps;

/// <summary>
/// Where a <see cref="SchemaStep{TInput,TOutput}"/> writes its output.
/// <c>Document</c> is the default and only non-loop mode (write at OutputPath, or merge at root).
/// <c>Discarded</c> suppresses the write entirely — used for side-effect-only foreach body steps,
/// so a body never mutates the shared workflow Data (which would race under RunParallel).
/// <c>Collected</c> (per-item write-back into a result array) is RESERVED for a future version and
/// is not implemented in v1; the loader never sets it. See the ForEach loader port design's
/// "Forward compatibility" section.
/// </summary>
public enum SchemaStepOutputMode
{
    Document,
    Discarded,
    Collected,
}
```

In `SchemaStep.cs`, add the two properties (next to `OutcomeFrom`):

```csharp
/// <summary>
/// When true, <see cref="ReadInput"/> binds <typeparamref name="TInput"/> from the current
/// foreach item (<c>ctx.Item</c>, which must be a JObject) instead of the whole workflow document.
/// The loader sets this on foreach body steps; default false preserves all existing behavior.
/// </summary>
public bool BindsFromItem { get; set; }

/// <summary>
/// Where this step's output is written. Default <see cref="SchemaStepOutputMode.Document"/> is the
/// existing behavior. The loader sets <see cref="SchemaStepOutputMode.Discarded"/> on foreach body
/// steps (side-effect-only). See <see cref="SchemaStepOutputMode"/>.
/// </summary>
public SchemaStepOutputMode OutputMode { get; set; } = SchemaStepOutputMode.Document;
```

Add the item-root resolver:

```csharp
private static JObject ResolveItemRoot(IStepExecutionContext ctx)
{
    if (ctx.Item is JObject itemObject)
    {
        return itemObject;
    }

    throw new InvalidOperationException(
        "A foreach body step binds from the current item, but the item was " +
        $"'{ctx.Item?.GetType().FullName ?? "null"}', not a JObject. v1 foreach requires an array " +
        "of objects for typed body binding (the scalar-item constraint).");
}
```

Change `WriteOutput` to gate on `OutputMode` (replace the method body):

```csharp
protected virtual void WriteOutput(JObject data, TOutput output)
{
    switch (OutputMode)
    {
        case SchemaStepOutputMode.Discarded:
            return;
        case SchemaStepOutputMode.Collected:
            throw new NotSupportedException(
                "SchemaStepOutputMode.Collected (per-item foreach write-back) is reserved for a " +
                "future version and is not implemented; the loader never sets it in v1.");
    }

    if (string.IsNullOrEmpty(OutputPath))
    {
        data.Merge(JObject.FromObject(output!), new JsonMergeSettings
        {
            MergeArrayHandling = MergeArrayHandling.Replace,
        });
        return;
    }

    WriteAtPath(data, OutputPath, JToken.FromObject(output!));
}
```

Change `RunAsync` to source the read root from the item in item-mode (replace the `var input = ReadInput(data);` line and keep the rest):

```csharp
var readRoot = BindsFromItem ? ResolveItemRoot(ctx) : data;
var input = ReadInput(readRoot);
var output = await Execute(input, ctx);
WriteOutput(data, output);
```

(`ReadInput`'s parameter is the read root; in item-mode it is the item JObject. `OutcomeFrom` is not present on body steps — validation forbids it — so it continues to read from `data`.)

- [ ] **Step 4: Write the test scaffolding**

Append to `SchemaStepItemModeTests.cs`:

```csharp
public interface IItemSink
{
    void Record(object dto);
    IReadOnlyList<object> Recorded { get; }
}

public sealed class ListItemSink : IItemSink
{
    private readonly object _gate = new();
    private readonly List<object> _items = new();
    public void Record(object dto) { lock (_gate) { _items.Add(dto); } }
    public IReadOnlyList<object> Recorded { get { lock (_gate) { return _items.ToArray(); } } }
}

public sealed class ItemDto { public string Name { get; set; } = ""; }

public sealed record Unit { public static readonly Unit Value = new(); }

public sealed class RecordItemStep : SchemaStep<ItemDto, Unit>
{
    private readonly IItemSink _sink;
    public RecordItemStep(IItemSink sink) => _sink = sink;
    protected override Task<Unit> Execute(ItemDto input, IStepExecutionContext ctx)
    {
        _sink.Record(input);
        return Task.FromResult(Unit.Value);
    }
}

public partial class SchemaStepItemModeTests
{
    // Foreach(constant collection) -> body RecordItemStep(BindsFromItem, Discarded).
    private static WorkflowDefinition BuildForeachOverConstant(string id, JArray collection, bool runParallel)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var foreachStep = new WorkflowStep<Foreach> { Id = 0, Name = "ForEach", ExternalId = "ForEach" };
        AddConstantObjectInput(foreachStep, typeof(Foreach), nameof(Foreach.Collection), collection);
        AddConstantObjectInput(foreachStep, typeof(Foreach), nameof(Foreach.RunParallel), runParallel);
        foreachStep.Children.Add(1);
        // No post-loop `next`: the loop is the whole workflow, so the container needs no outcome.

        var body = new WorkflowStep<RecordItemStep> { Id = 1, Name = "Record", ExternalId = "Record" };
        AddConstantObjectInput(body, typeof(RecordItemStep), nameof(SchemaStep<object, object>.Binder), new JsonPathBinder());
        AddConstantObjectInput(body, typeof(RecordItemStep), nameof(SchemaStep<object, object>.BindsFromItem), true);
        AddConstantObjectInput(body, typeof(RecordItemStep), nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);

        definition.Steps.Add(foreachStep);
        definition.Steps.Add(body);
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

(Body binds the whole item — `InputPath` omitted, so `ReadInput` selects the whole item JObject and deserializes to `ItemDto`.)

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test Switchyard.sln --filter Body_step_binds_each_item_as_typed_input_and_does_not_mutate_data`
Expected: PASS — body recorded `a,b,c` as typed `ItemDto`; `Data` still has only `untouched:original` (Discarded suppressed the write).

- [ ] **Step 6: Run the full suite (no regressions)**

Run: `dotnet test Switchyard.sln`
Expected: PASS — existing tests unchanged (`BindsFromItem` defaults false, `OutputMode` defaults `Document`).

- [ ] **Step 7: Commit**

```bash
git add src/Switchyard.Workflows/Steps/ src/Switchyard.Workflows.Tests/SchemaStepItemModeTests.cs
git commit -m "feat: SchemaStep item-mode binding and OutputMode (Document/Discarded/Collected-reserved)"
```

---

### Task 2: Loader — the `foreach` step shape

**Files:**
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinition.cs` (add `foreach`/`do`/`runParallel` to `StepDefinition`)
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (id flattening + `BuildForeachStep`)
- Modify: `NOTES.md` (document the `foreach` JSON shape)
- Test: `src/Switchyard.Workflows.Tests/LoaderForeachTests.cs`

**Interfaces:**
- Consumes (from Task 1): `SchemaStep.BindsFromItem`, `SchemaStep.OutputMode`, `SchemaStepOutputMode`, and the test-local `IItemSink`/`ListItemSink`/`ItemDto`/`Unit`/`RecordItemStep` — reuse them by referencing the same namespace (`Switchyard.Workflows.Tests`); do NOT redefine them.
- Produces on `StepDefinition`: `string? Foreach`, `List<StepDefinition>? Do`, `bool RunParallel`.
- Produces on the loader: private `WorkflowStep BuildForeachStep(...)` and a flattened id-assignment that includes body steps.

- [ ] **Step 1: Write the failing test**

```csharp
using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class LoaderForeachTests
{
    private const string ForeachJson = """
    {
      "id": "notify-each",
      "version": 1,
      "steps": [
        {
          "id": "loop",
          "stepType": "foreach",
          "foreach": "$.items",
          "runParallel": false,
          "do": [
            { "id": "record", "stepType": "RecordItemStep" }
          ]
        }
      ]
    }
    """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loads_foreach_from_json_binds_items_typed_and_leaves_data_unmutated(bool runParallel)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("RecordItemStep", typeof(RecordItemStep)));
        var json = ForeachJson.Replace("\"runParallel\": false", $"\"runParallel\": {runParallel.ToString().ToLowerInvariant()}");
        var definition = loader.Load(json);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JObject
            {
                ["items"] = new JArray(new JObject { ["Name"] = "a" }, new JObject { ["Name"] = "b" }),
                ["untouched"] = "original",
            };
            var wfId = await host.StartWorkflow("notify-each", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Cast<ItemDto>().Select(d => d.Name).OrderBy(n => n).Should().Equal("a", "b");
            ((JObject)instance.Data)["untouched"]!.Value<string>().Should().Be("original");
        }
        finally
        {
            host.Stop();
        }
    }

    private static SwitchyardDefinitionLoader BuildLoader(
        IServiceProvider provider, params (string name, Type type)[] stepTypes)
    {
        var registry = new StepTypeRegistry();
        foreach (var (name, type) in stepTypes) registry.Register(name, type);
        return new SwitchyardDefinitionLoader(
            registry,
            new StepErrorPolicyStore(),
            new StepSchemaProvider(),
            new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string id, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(id);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated) return instance;
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("never persisted");
    }
}
```

Before writing this test, open `src/Switchyard.Workflows.Tests/LoaderLeafTests.cs` and `LoaderBranchingTests.cs` and copy their exact loader-construction helper (constructor arg order, the concrete `IStepTypeRegistry`/`IStepErrorPolicyStore`/`IStepSchemaProvider`/`IBinderRegistry` types and their `Register` method name). The `BuildLoader` above is the intended shape; reconcile its type names and the `stepType` registration call with what those existing tests actually use, since they are the established pattern.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Switchyard.sln --filter Loads_foreach_from_json_binds_items_typed_and_leaves_data_unmutated`
Expected: FAIL — `StepDefinition` has no `Foreach`/`Do`/`RunParallel`; the loader throws or mis-handles the unknown shape (a `foreach` step with no `next`/`outcomes` currently builds an inert leaf).

- [ ] **Step 3: Add the POCO fields**

In `SwitchyardDefinition.cs`, add to `StepDefinition` (after `OnError`):

```csharp
/// <summary>
/// FOREACH SHAPE. The collection expression (in the workflow's inputLanguage) selecting the array
/// to iterate, evaluated against the parent document. Presence makes this a foreach container step;
/// it must carry <see cref="Do"/> and must NOT carry <see cref="Outcomes"/>/<see cref="OutcomeFrom"/>.
/// </summary>
[JsonProperty("foreach")]
public string? Foreach { get; set; }

/// <summary>
/// FOREACH SHAPE. The loop body: an ordered, non-empty list of leaf-only, side-effect-only body
/// steps. Each binds the current item as its typed input (BindsFromItem) and must not declare
/// outcomes/outcomeFrom/outputPath or its own foreach (v1: leaf-only bodies).
/// </summary>
[JsonProperty("do")]
public List<StepDefinition>? Do { get; set; }

/// <summary>
/// FOREACH SHAPE. Iterate in parallel when true. Optional; defaults false (sequential).
/// </summary>
[JsonProperty("runParallel")]
public bool RunParallel { get; set; }
```

- [ ] **Step 4: Add id-flattening and `BuildForeachStep` to the loader**

In `SwitchyardDefinitionLoader.cs`:

(a) Replace the top-level id-assignment loop in `Load` (the `for` loop building `idsByStringId` from `parsed.Steps[i].Id`) with a flattening pass that also assigns ids to body steps, contiguously after their container:

```csharp
// Flatten to id order: each top-level step, and — immediately after a foreach container — its
// body steps. This gives every step (top-level and body) a sequential int id in the flat
// WorkflowDefinition.Steps space, keeps a foreach container's first body at container.Id + 1
// (workflow-core's own Do convention), and lets body-internal `next` resolve through one map.
var flat = new List<StepDefinition>();
foreach (var top in parsed.Steps)
{
    flat.Add(top);
    if (top.Foreach is not null)
    {
        foreach (var body in top.Do ?? new List<StepDefinition>())
        {
            flat.Add(body);
        }
    }
}

var idsByStringId = new Dictionary<string, int>(StringComparer.Ordinal);
for (var i = 0; i < flat.Count; i++)
{
    var stringId = flat[i].Id;
    if (string.IsNullOrEmpty(stringId))
    {
        throw new InvalidOperationException($"Workflow '{parsed.Id}': a step at flat index {i} has no 'id'.");
    }

    if (!idsByStringId.TryAdd(stringId, i))
    {
        throw new InvalidOperationException($"Workflow '{parsed.Id}': duplicate step id '{stringId}'.");
    }
}
```

(b) Replace the build loop so each top-level step is dispatched by shape, and body steps are built inside the foreach build (they are NOT iterated at top level). The container and its body steps must be added to `definition.Steps` in id order (container first, then its bodies):

```csharp
foreach (var stepDefinition in parsed.Steps)
{
    if (stepDefinition.Foreach is not null)
    {
        BuildForeachStep(
            definition, stepDefinition, resolvedBinder, idsByStringId, parsed.Id, parsed.Version,
            _stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService, pendingGuards);
        continue;
    }

    var stepBodyType = _stepTypes.Resolve(stepDefinition.StepType);
    var step = BuildStep(
        stepBodyType, idsByStringId[stepDefinition.Id], stepDefinition, resolvedBinder, idsByStringId,
        parsed.Id, parsed.Version, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService, pendingGuards);
    definition.Steps.Add(step);
}
```

Note the change from the old `for (i...)` / `BuildStep(..., i, ...)`: the top-level `BuildStep` now takes `idsByStringId[stepDefinition.Id]` as its int id (not the array index), because body steps shift subsequent top-level ids.

(c) Add `BuildForeachStep` (the stock `Foreach` container plus its body steps). The `Collection` is wired via the spike's `Expression.Call(binder.Select)` delegate; `stepType` on a foreach container is ignored (the container is always `WorkflowCore.Primitives.Foreach`):

```csharp
private static void BuildForeachStep(
    WorkflowDefinition definition,
    StepDefinition stepDefinition,
    IPathBinder resolvedBinder,
    IReadOnlyDictionary<string, int> idsByStringId,
    string workflowId,
    int workflowVersion,
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore stepErrorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService serviceProviderIsService,
    List<PendingUnmatchedOutcomeGuard> pendingGuards)
{
    ValidateForeachShape(stepDefinition, workflowId);   // Task 3 adds the body; a no-op stub here is fine for Task 2.

    var containerId = idsByStringId[stepDefinition.Id];
    var container = new WorkflowStep<Foreach>
    {
        Id = containerId,
        Name = stepDefinition.Id,
        ExternalId = stepDefinition.Id,
    };

    // Collection: (object data) => (IEnumerable)binder.Select((JObject)data, "<foreach expr>")
    var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
    var dataParam = Expression.Parameter(typeof(object), "data");
    var selectCall = Expression.Call(
        Expression.Constant(resolvedBinder, typeof(IPathBinder)),
        selectMethod,
        Expression.Convert(dataParam, typeof(JObject)),
        Expression.Constant(stepDefinition.Foreach, typeof(string)));
    var collectionSource = Expression.Lambda(Expression.Convert(selectCall, typeof(IEnumerable)), dataParam);
    var collectionTarget = (Expression<Func<Foreach, IEnumerable>>)(x => x.Collection);
    container.Inputs.Add(new MemberMapParameter(collectionSource, collectionTarget));

    AddConstantObjectInput(container, typeof(Foreach), nameof(Foreach.RunParallel), stepDefinition.RunParallel);

    var body = stepDefinition.Do!;
    container.Children.Add(idsByStringId[body[0].Id]);

    // Post-loop continuation (leaf shape): null-matching ValueOutcome -> `next`, if any.
    if (!string.IsNullOrEmpty(stepDefinition.Next))
    {
        if (!idsByStringId.TryGetValue(stepDefinition.Next, out var nextIntId))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' declares next " +
                $"'{stepDefinition.Next}', which does not match any step id in this workflow.");
        }

        container.Outcomes.Add(new ValueOutcome
        {
            Value = (Expression<Func<object, object>>)(_ => null!),
            NextStep = nextIntId,
            ExternalNextStepId = stepDefinition.Next,
        });
    }

    definition.Steps.Add(container);

    // Body steps: normal SchemaSteps, item-bound and side-effect-only, chained by their own `next`.
    foreach (var bodyDef in body)
    {
        var bodyType = stepTypes.Resolve(bodyDef.StepType);
        var bodyStep = BuildStep(
            bodyType, idsByStringId[bodyDef.Id], bodyDef, resolvedBinder, idsByStringId,
            workflowId, workflowVersion, stepErrorPolicyStore, schemaProvider, serviceProviderIsService, pendingGuards);

        AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.BindsFromItem), true);
        AddConstantObjectInput(bodyStep, bodyType, nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);

        definition.Steps.Add(bodyStep);
    }
}
```

Add a temporary no-op `ValidateForeachShape` (Task 3 fills it in):

```csharp
private static void ValidateForeachShape(StepDefinition stepDefinition, string workflowId) { }
```

Add the required usings to the loader if missing: `using System.Collections;` (for `IEnumerable`), `using WorkflowCore.Primitives;` (for `Foreach`), `using Switchyard.Workflows.Steps;` (for `SchemaStep`/`SchemaStepOutputMode`).

Note on `BuildStep` reuse for body steps: `BuildStep` already wires `InputPath`/`OutputPath`/`Binder` and the leaf `next` outcome. For a body step, `outputPath` is absent (Task 3 rejects it), so no write target is wired; `BindsFromItem`/`OutputMode` are layered on top by the two `AddConstantObjectInput` calls above. `BuildStep`'s `ValidateRoutingShape` call must not choke on a body leaf — a body step with only `next` (or nothing) is a valid leaf, so this composes.

- [ ] **Step 5: Run test to verify it passes**

Run: `dotnet test Switchyard.sln --filter Loads_foreach_from_json_binds_items_typed_and_leaves_data_unmutated`
Expected: PASS for both `runParallel` false and true — items bound typed as `ItemDto`, `Data.untouched` unchanged.

- [ ] **Step 6: Document the `foreach` shape**

Add a `### foreach` subsection to `NOTES.md` (near the step-shape/wiring documentation), covering: the JSON shape (`stepType: "foreach"` marker, `foreach` expression, `runParallel`, `do`, `next`); that inside `do`, a body step's `inputPath` binds against the current item (`$` means the item, not the document); that bodies are leaf-only and side-effect-only in v1 (no `outputPath`/`outcomes`); and that items must be objects for typed binding. Keep it to the wiring contract, no hard word wraps.

- [ ] **Step 7: Run the full suite**

Run: `dotnet test Switchyard.sln`
Expected: PASS — all existing tests plus the new foreach test.

- [ ] **Step 8: Commit**

```bash
git add src/Switchyard.Workflows/Loading/ src/Switchyard.Workflows.Tests/LoaderForeachTests.cs NOTES.md
git commit -m "feat: load JSON foreach step into stock Foreach primitive with item-bound side-effect bodies"
```

---

### Task 3: Load-time validation for the `foreach` shape

**Files:**
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (fill in `ValidateForeachShape`; extend `ValidateRoutingShape`)
- Test: `src/Switchyard.Workflows.Tests/LoaderForeachValidationTests.cs`

**Interfaces:**
- Consumes: `BuildForeachStep`/`ValidateForeachShape` (Task 2), `StepDefinition.Foreach`/`Do`/`RunParallel`.

- [ ] **Step 1: Write the failing tests**

```csharp
using System;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Schemas;
using WorkflowCore.Interface;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class LoaderForeachValidationTests
{
    private static SwitchyardDefinitionLoader BuildLoader()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        var provider = services.BuildServiceProvider();
        var registry = new StepTypeRegistry();
        registry.Register("RecordItemStep", typeof(RecordItemStep));
        return new SwitchyardDefinitionLoader(
            registry, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    private static string Wrap(string step) =>
        $$"""{ "id": "wf", "version": 1, "steps": [ {{step}} ] }""";

    [Fact]
    public void Rejects_foreach_with_empty_do()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*empty*do*");
    }

    [Fact]
    public void Rejects_foreach_with_non_foreach_stepType()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "NotForeach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "RecordItemStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*stepType*foreach*");
    }

    [Fact]
    public void Rejects_foreach_with_empty_expression()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "", "do": [ { "id": "b", "stepType": "RecordItemStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*foreach*expression*");
    }

    [Fact]
    public void Rejects_foreach_that_also_declares_outcomes()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "outcomes": { "a": "b" }, "do": [ { "id": "b", "stepType": "RecordItemStep" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*foreach*outcomes*");
    }

    [Fact]
    public void Rejects_body_step_with_outputPath()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "RecordItemStep", "outputPath": "$.x" } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*outputPath*");
    }

    [Fact]
    public void Rejects_body_step_with_outcomes()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "RecordItemStep", "outcomeFrom": "$.d", "outcomes": { "a": "b" } } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*body step*leaf*");
    }

    [Fact]
    public void Rejects_nested_foreach_in_body()
    {
        var json = Wrap("""{ "id": "loop", "stepType": "foreach", "foreach": "$.items", "do": [ { "id": "b", "stepType": "foreach", "foreach": "$.inner", "do": [ { "id": "c", "stepType": "RecordItemStep" } ] } ] }""");
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*nested foreach*");
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test Switchyard.sln --filter LoaderForeachValidationTests`
Expected: FAIL — `ValidateForeachShape` is a no-op stub, so these load without throwing (or throw the wrong message).

- [ ] **Step 3: Implement `ValidateForeachShape`**

Fill in `ValidateForeachShape` (replace the no-op stub). Note: `ValidateRoutingShape` needs no change — the Task 2 build loop dispatches a `foreach` step to `BuildForeachStep` before it could reach `BuildStep`/`ValidateRoutingShape`, so a foreach step never hits the leaf/branch checks; body steps that do reach `BuildStep` are leaves (nested foreach is rejected here first).

```csharp
private static void ValidateForeachShape(StepDefinition stepDefinition, string workflowId)
{
    if (!string.Equals(stepDefinition.StepType, "foreach", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' declares stepType " +
            $"'{stepDefinition.StepType}' — a foreach container's stepType must be the literal " +
            "'foreach' (it is a marker, never resolved to a step class).");
    }

    if (stepDefinition.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(stepDefinition.OutcomeFrom))
    {
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': step '{stepDefinition.Id}' declares 'foreach' and also " +
            "'outcomes'/'outcomeFrom' — a foreach is a container, not a branch point.");
    }

    if (string.IsNullOrWhiteSpace(stepDefinition.Foreach))
    {
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' has an empty 'foreach' " +
            "expression — it must name the collection to iterate.");
    }

    if (stepDefinition.Do is not { Count: > 0 })
    {
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': foreach step '{stepDefinition.Id}' has an empty 'do' body — " +
            "a foreach must declare at least one body step.");
    }

    foreach (var bodyDef in stepDefinition.Do)
    {
        if (bodyDef.Foreach is not null)
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares its own 'foreach' " +
                "— nested foreach is not supported in v1 (leaf-only bodies).");
        }

        if (bodyDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(bodyDef.OutcomeFrom))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares 'outcomes'/" +
                "'outcomeFrom' — v1 loop bodies are leaf-only (no branching inside a loop).");
        }

        if (!string.IsNullOrEmpty(bodyDef.OutputPath))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': foreach body step '{bodyDef.Id}' declares 'outputPath' — v1 " +
                "loop bodies are side-effect-only and must not write output back into the document. " +
                "('outputPath' on a body step is reserved for a future per-item write-back feature.)");
        }
    }
}
```

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test Switchyard.sln --filter LoaderForeachValidationTests`
Expected: PASS — each rejection throws `InvalidOperationException` with a message naming the offending step.

- [ ] **Step 5: Run the full suite**

Run: `dotnet test Switchyard.sln`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderForeachValidationTests.cs
git commit -m "feat: fail-fast load-time validation for the foreach step shape"
```

---

## Self-Review

- **Spec coverage:** §JSON schema → Task 2 (POCO + `BuildForeachStep`, `foreach`/`runParallel`/`do`/`next`) and Task 2 Step 6 (docs); §Runtime binding model (`SchemaStep` item-mode, `OutputMode` Document/Discarded/Collected-reserved) → Task 1; §Loader wiring (id flatten, container build, body build, guard machinery untouched) → Task 2; §Load-time validation (foreach stepType marker, foreach XOR outcomes, reject body outcomes/outputPath, empty do/foreach, nested foreach) → Task 3; §Testing (typed item binding, side-effects-per-item, Data-unmutated, sequential+parallel, validation rejections, 78 stay green) → Tasks 1–3. §Forward compatibility (`Collected` reserved) → Task 1's enum + reserved throw. Out-of-scope items are not implemented, as intended.
- **Placeholder scan:** no TBDs. The one deliberate stub (`ValidateForeachShape` no-op in Task 2) is explicitly introduced in Task 2 Step 4 and filled in Task 3 Step 3 — a real, named handoff, not a placeholder. Task 2 Step 1 instructs reconciling `BuildLoader` against the existing `LoaderLeafTests`/`LoaderBranchingTests` helper because the exact concrete-type names (`StepTypeRegistry`, `StepErrorPolicyStore`, `StepSchemaProvider`, `BinderRegistry`, and the `Register` call) must match what the repo actually exposes — the implementer confirms them from those files rather than trusting this plan's guess.
- **Type consistency:** `BindsFromItem` (bool), `OutputMode`/`SchemaStepOutputMode` (`Document`/`Discarded`/`Collected`), `IItemSink.Record(object)`/`Recorded`, `ItemDto.Name`, `RecordItemStep : SchemaStep<ItemDto, Unit>`, `AddConstantObjectInput(WorkflowStep, Type, string, object)`, and the loader's `BuildForeachStep`/`ValidateForeachShape` are used identically across tasks. `Foreach.Collection`/`Foreach.RunParallel`/`WorkflowStep.Children`/`ValueOutcome`/`MemberMapParameter` match the spike-verified workflow-core 3.14.0 signatures. Task 2 reuses Task 1's test types (`IItemSink`/`RecordItemStep`/`ItemDto`) by namespace rather than redefining them.
- **Cross-task hazard:** Task 2's `BuildStep` reuse for body steps assumes `BuildStep` tolerates a leaf body step (only `next`/nothing) — noted in Task 2 Step 4. If `BuildStep`'s `ValidateStepConstructible`/`ValidateRoutingShape` rejects a body leaf, the implementer surfaces it (it should not: a `next`-only or terminal leaf is the existing valid leaf shape).
