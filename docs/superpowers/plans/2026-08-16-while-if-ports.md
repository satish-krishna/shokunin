# `while` and `if` Loader Ports Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add the `while` and `if` control structures to the loader as two `IStepShapeStrategy` implementations on the merged strategy layer, introducing a JMESPath-to-bool predicate that terminates the instance on a non-boolean resolution.

**Architecture:** `IfStrategy` and `WhileStrategy` mirror the existing `ForeachStrategy` but simpler (no item-mode, no discarded output, no parallel) — a stock `If`/`While` primitive whose bool `Condition` is wired from a predicate delegate, with leaf-only `Data`-binding bodies. A shared `PredicateCondition` helper wires the predicate and throws-on-non-bool; the foreach body-routing validation is generalized into an orchestrator-owned `ContainerBodyRouting`.

**Tech Stack:** .NET 10, C#, WorkflowCore 3.14.0 (stock `WorkflowCore.Primitives.If`/`While`), Newtonsoft `JObject`, xUnit + FluentAssertions.

**Spec:** `docs/superpowers/specs/2026-08-16-while-if-ports-design.md` — read it alongside this plan.

## Global Constraints

- **Additive on the strategy layer.** Each new strategy is inserted into the loader's `_strategies` list BEFORE the always-true `SchemaStepStrategy` fallback (strategy contract caveat #1). Bodies are leaf-only, so the single-level `ChildSteps` flatten is untouched (caveat #2).
- **Reuse stock primitives; never fork workflow-core.** `WorkflowCore.Primitives.If`/`While`, wired via public model types (`WorkflowStep<>`, `MemberMapParameter`, `ValueOutcome`). No DLINQ / `WorkflowCore.DSL` / `System.Linq.Dynamic.Core`.
- **JObject data model.** Predicate bodies bind the whole `Data` document (no per-item context).
- **The existing 93 tests stay green.** The only pre-existing code touched is the foreach body-routing extract, which MUST preserve foreach's exact diagnostic strings (asserted by `LoaderForeachValidationTests`). A foreach test that needs editing means the extract changed behavior — STOP.
- **Terminate-on-non-bool is verified.** An Input-assignment throw routes to the step's `ErrorBehavior` (`WorkflowExecutor.cs:77-84,180` → `HandleStepException` `ExecutionResultProcessor.cs:126` → `TerminateHandler.cs:23`, source at `D:\Repos\workflow-core` @ `v3.14.0`). So a container step with `ErrorBehavior=Terminate` whose `Condition` delegate throws ends `Terminated`.
- **`if` then-only; `while` unbounded (documented risk); container error behavior forced to `Terminate`.**
- Build/test: `dotnet test Switchyard.sln`. `main` protection-locked (PR). The LSP emits phantom cross-branch errors — trust `dotnet build`/`dotnet test`, verify a suspicious duplicate with `git ls-files`.

### Reference: the template

`src/Switchyard.Workflows/Loading/Shapes/ForeachStrategy.cs` is the shape to mirror: primary-constructor deps `(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider, IServiceProviderIsService)`; `Handles`/`ChildSteps`/`ValidateDefinition`/`Build`; the collection delegate wiring (its lines 105-116); body steps via `SchemaStepBuilder.BuildStep(bodyType, idsByStringId[bodyDef.Id], bodyDef, resolvedBinder, idsByStringId, workflowId, workflowVersion, errorPolicyStore, schemaProvider, spis, pendingGuards)`. The loader constructs strategies at `SwitchyardDefinitionLoader.cs:201-205` and runs the `ValidateDefinition` pass at `:323`.

---

### Task 1: Shared foundations — POCO fields, `ContainerBodyRouting`, `PredicateCondition`

**Files:**
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinition.cs` (add `If`/`While` fields)
- Create: `src/Switchyard.Workflows/Loading/ContainerBodyRouting.cs`
- Modify: `src/Switchyard.Workflows/Loading/Shapes/ForeachStrategy.cs` (drop the private routing method; call the extract)
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (call `ContainerBodyRouting.Validate` once)
- Create: `src/Switchyard.Workflows/Loading/PredicateCondition.cs`
- Test: `src/Switchyard.Workflows.Tests/PredicateConditionTests.cs`

**Interfaces:**
- Produces: `StepDefinition.If` (`[JsonProperty("if")] string?`), `StepDefinition.While` (`[JsonProperty("while")] string?`).
- Produces: `internal static class ContainerBodyRouting { void Validate(SwitchyardDefinition parsed, string workflowId); }`.
- Produces: `internal static class PredicateCondition { bool ToBool(JToken? token, string workflowId, string stepId, string expr); LambdaExpression BuildSource(IPathBinder binder, string workflowId, string stepId, string expr); }`.

- [ ] **Step 1: Add the POCO fields**

In `SwitchyardDefinition.cs`, add to `StepDefinition` (near `Foreach`/`Do`/`RunParallel`):

```csharp
/// <summary>IF/WHILE SHAPE. The boolean predicate expression (in the workflow's inputLanguage),
/// evaluated against the whole Data document. Presence makes this an `if`/`while` container step.</summary>
[JsonProperty("if")]
public string? If { get; set; }

/// <summary>IF/WHILE SHAPE. See <see cref="If"/> — the `while` predicate, re-evaluated each iteration.</summary>
[JsonProperty("while")]
public string? While { get; set; }
```

- [ ] **Step 2: Extract `ContainerBodyRouting` (generalize the foreach routing, preserving its diagnostics)**

Create `ContainerBodyRouting.cs` (`internal static class`). Move the body of `ForeachStrategy.ValidateForeachBodyRouting` (currently `ForeachStrategy.cs:251-369`) into `ContainerBodyRouting.Validate(SwitchyardDefinition parsed, string workflowId)`, generalized so a container is any step with `Foreach`/`If`/`While` set plus a `Do` body. Introduce a `kind` word per container = `step.Foreach is not null ? "foreach" : step.If is not null ? "if" : "while"`, and substitute it into the message slots that currently hard-code `foreach` — specifically:
  - the container-identity slots: `"{kind} body step '{id}'"`, `"(foreach '{topId}')"` → `"({kind} '{topId}')"`, and `"foreach loop body step"` → `"{kind} loop body step"`.
  - Keep every other character of every message verbatim (the tails `"a loop body step may only route to a sibling body step; routing out of the loop body is not supported."` and `"routing into a loop body from outside it is not supported."` are unchanged).

For a foreach container `kind == "foreach"`, so every message is byte-identical to today's — that is the behavior-preservation requirement (`LoaderForeachValidationTests` asserts these strings). Container detection replaces `top.Foreach is null || top.Do is not { Count: > 0 }` with `(top.Foreach is null && top.If is null && top.While is null) || top.Do is not { Count: > 0 }`, and `allBodyIds`/`siblingsByBodyId` are built across all three container kinds.

- [ ] **Step 3: Rewire `ForeachStrategy` and the loader to use the extract**

In `ForeachStrategy.cs`: delete the private `ValidateForeachBodyRouting` method, and remove its call from `ValidateDefinition` (which now does ONLY the foreach-shape pre-pass loop). In `SwitchyardDefinitionLoader.cs`, immediately AFTER the `foreach (var strategy in _strategies) strategy.ValidateDefinition(ctx);` pass (`:323`), add `ContainerBodyRouting.Validate(parsed, parsed.Id);`. This keeps the exact order — every container's shape pre-pass (in the `ValidateDefinition` pass) runs before the single cross-container routing check — and makes routing orchestrator-owned, which is correct now that it spans all container kinds. (Refinement over the spec's "each strategy calls it": once, at the orchestrator, avoids 3× redundant validation and mis-ownership.)

- [ ] **Step 4: Run the full suite — foreach behavior preserved**

Run: `dotnet test Switchyard.sln`
Expected: PASS, all 93, ZERO test edits. If any `LoaderForeachValidationTests` routing test fails, the `kind`-substitution changed a foreach message — STOP and reconcile it byte-for-byte.

- [ ] **Step 5: Write `PredicateCondition` and its test (the JMESPath-to-bool check)**

Create `PredicateConditionTests.cs`:

```csharp
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class PredicateConditionTests
{
    [Theory]
    [InlineData("total > `100`", true)]
    [InlineData("total > `999`", false)]
    public void Jmespath_boolean_expression_resolves_to_a_bool_token(string expr, bool expected)
    {
        var data = new JObject { ["total"] = 500 };
        var token = new JmesPathBinder().Select(data, expr);
        token.Should().BeOfType<JValue>().Which.Type.Should().Be(JTokenType.Boolean);
        Switchyard.Workflows.Loading.PredicateCondition.ToBool(token, "wf", "step", expr).Should().Be(expected);
    }

    [Fact]
    public void Non_boolean_resolution_throws_naming_step_and_expr()
    {
        var token = new JObject { ["x"] = 1 }.SelectToken("x"); // a number, not a bool
        var act = () => Switchyard.Workflows.Loading.PredicateCondition.ToBool(token, "wf", "cond1", "x");
        act.Should().Throw<System.InvalidOperationException>().WithMessage("*cond1*x*boolean*");
    }
}
```

- [ ] **Step 6: Run to verify it fails**

Run: `dotnet test Switchyard.sln --filter PredicateConditionTests`
Expected: FAIL — `PredicateCondition` undefined.

- [ ] **Step 7: Implement `PredicateCondition`**

Create `PredicateCondition.cs`:

```csharp
using System;
using System.Linq.Expressions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;

namespace Switchyard.Workflows.Loading;

/// <summary>
/// Wires an `if`/`while` boolean predicate onto a stock If/While primitive's `bool Condition`.
/// The source lambda evaluates the predicate over the JObject Data and converts the result to a
/// bool via <see cref="ToBool"/>, which THROWS on any non-boolean resolution -- combined with the
/// container step's ErrorBehavior=Terminate, a malformed predicate ends the instance Terminated
/// (never silent-false, never uncapped retry).
/// </summary>
internal static class PredicateCondition
{
    public static bool ToBool(JToken? token, string workflowId, string stepId, string expr)
    {
        if (token is JValue { Type: JTokenType.Boolean } value)
        {
            return (bool)value.Value!;
        }

        var describe = token is null ? "no match (null)" : $"a {token.Type} ('{token}')";
        throw new InvalidOperationException(
            $"Workflow '{workflowId}': step '{stepId}' condition '{expr}' resolved to {describe}, " +
            "not a boolean. An if/while predicate must resolve to a JSON boolean.");
    }

    // (object data) => PredicateCondition.ToBool(binder.Select((JObject)data, expr), wf, stepId, expr)
    public static LambdaExpression BuildSource(IPathBinder binder, string workflowId, string stepId, string expr)
    {
        var selectMethod = typeof(IPathBinder).GetMethod(nameof(IPathBinder.Select))!;
        var toBoolMethod = typeof(PredicateCondition).GetMethod(nameof(ToBool))!;
        var dataParam = Expression.Parameter(typeof(object), "data");
        var selectCall = Expression.Call(
            Expression.Constant(binder, typeof(IPathBinder)),
            selectMethod,
            Expression.Convert(dataParam, typeof(JObject)),
            Expression.Constant(expr, typeof(string)));
        var toBoolCall = Expression.Call(
            toBoolMethod, selectCall,
            Expression.Constant(workflowId, typeof(string)),
            Expression.Constant(stepId, typeof(string)),
            Expression.Constant(expr, typeof(string)));
        return Expression.Lambda(toBoolCall, dataParam);
    }
}
```

- [ ] **Step 8: Run the full suite**

Run: `dotnet test Switchyard.sln`
Expected: PASS — `PredicateConditionTests` green, all others unchanged.

- [ ] **Step 9: Commit**

```bash
git add src/Switchyard.Workflows/Loading/ src/Switchyard.Workflows.Tests/PredicateConditionTests.cs
git commit -m "feat: if/while POCO fields, ContainerBodyRouting extract, PredicateCondition helper"
```

---

### Task 2: `IfStrategy`

**Files:**
- Create: `src/Switchyard.Workflows/Loading/Shapes/IfStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (register)
- Test: `src/Switchyard.Workflows.Tests/LoaderIfTests.cs`

**Interfaces:**
- Consumes: `PredicateCondition` (Task 1), `SchemaStepBuilder`, `StepInputs`, `ContainerBodyRouting` (via the loader), `StepDefinition.If`.
- Produces: `internal sealed class IfStrategy(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider, IServiceProviderIsService) : IStepShapeStrategy`.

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

public class LoaderIfTests
{
    private const string IfJson = """
    {
      "id": "maybe", "version": 1,
      "inputLanguage": "jmespath",
      "steps": [
        { "id": "gate", "stepType": "if", "if": "run", "do": [ { "id": "body", "stepType": "RecordItemStep" } ], "next": "done" },
        { "id": "done", "stepType": "AfterLoopStep" }
      ]
    }
    """;

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task If_runs_body_when_true_and_skips_when_false(bool run, int expectedBodyRuns)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<RecordItemStep>();
        services.AddTransient<AfterLoopStep>();
        var provider = services.BuildServiceProvider();

        var loader = LoaderTestHarness.BuildLoader(provider,
            ("RecordItemStep", typeof(RecordItemStep)), ("AfterLoopStep", typeof(AfterLoopStep)));
        var definition = loader.Load(IfJson);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JObject { ["run"] = run };
            var wfId = await host.StartWorkflow("maybe", data);
            var instance = await LoaderTestHarness.WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            sink.Recorded.Where(x => x as string != "__after__").Should().HaveCount(expectedBodyRuns);
            sink.Recorded.Should().Contain("__after__"); // continues to `next` either way
        }
        finally { host.Stop(); }
    }

    [Fact]
    public async Task If_terminates_when_predicate_is_not_boolean()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        services.AddSingleton<IItemSink>(new ListItemSink());
        services.AddTransient<RecordItemStep>();
        services.AddTransient<AfterLoopStep>();
        var provider = services.BuildServiceProvider();
        var loader = LoaderTestHarness.BuildLoader(provider,
            ("RecordItemStep", typeof(RecordItemStep)), ("AfterLoopStep", typeof(AfterLoopStep)));
        var definition = loader.Load(IfJson);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JObject { ["run"] = 42 }; // a number, not a boolean
            var wfId = await host.StartWorkflow("maybe", data);
            var instance = await LoaderTestHarness.WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Terminated);
        }
        finally { host.Stop(); }
    }
}
```

This test references `LoaderTestHarness.BuildLoader`/`WaitForCompletionOrTimeout` and `RecordItemStep`/`AfterLoopStep`/`IItemSink`/`ListItemSink`. Before writing it, check `LoaderForeachTests.cs` for the exact loader-construction helper and reuse those existing test types (they were added by the foreach work and are on `main`); if the helpers are inlined per-file rather than in a shared `LoaderTestHarness`, either add a small shared `LoaderTestHarness` static class or inline the same construction here — match what the repo actually has, do not invent a helper that isn't there.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test Switchyard.sln --filter LoaderIfTests`
Expected: FAIL — `if` is unhandled; `SchemaStepStrategy` (the fallback) tries to resolve stepType `"if"` and fails, or the definition mis-builds.

- [ ] **Step 3: Write `IfStrategy`**

Mirror `ForeachStrategy`, simpler. `Handles` → `step.If is not null`; `ChildSteps` → `step.Do ?? Enumerable.Empty<StepDefinition>()`; `ValidateDefinition` → for each `step.If is not null`, validate the shape (below); NO body-routing here (the loader runs `ContainerBodyRouting` once). `Build`:

```csharp
public void Build(StepDefinition step, LoadContext ctx)
{
    ValidateIfShape(step, ctx.WorkflowId);

    var container = new WorkflowStep<If>
    {
        Id = ctx.IdsByStringId[step.Id],
        Name = step.Id,
        ExternalId = step.Id,
        ErrorBehavior = WorkflowErrorHandling.Terminate, // a non-bool predicate terminates the instance
    };

    var conditionSource = PredicateCondition.BuildSource(ctx.Binder, ctx.WorkflowId, step.Id, step.If!);
    container.Inputs.Add(new MemberMapParameter(conditionSource, (Expression<Func<If, bool>>)(x => x.Condition)));

    var body = step.Do!;
    container.Children.Add(ctx.IdsByStringId[body[0].Id]);

    if (!string.IsNullOrEmpty(step.Next))
    {
        if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
        {
            throw new InvalidOperationException(
                $"Workflow '{ctx.WorkflowId}': if step '{step.Id}' declares next '{step.Next}', " +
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

    foreach (var bodyDef in body)
    {
        var bodyType = stepTypes.Resolve(bodyDef.StepType);
        var bodyStep = SchemaStepBuilder.BuildStep(
            bodyType, ctx.IdsByStringId[bodyDef.Id], bodyDef, ctx.Binder, ctx.IdsByStringId,
            ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);
        ctx.Definition.Steps.Add(bodyStep); // plain body step: no BindsFromItem, no OutputMode override
    }
}
```

`ValidateIfShape` mirrors `ForeachStrategy.ValidateForeachShape` with `"if"` as the marker, `step.If` as the predicate, and the same leaf-only body checks (reject a body carrying `Foreach`/`If`/`While`/`Outcomes`/`OutcomeFrom`; `outputPath` is allowed on an `if`/`while` body since they are NOT side-effect-only — so do NOT reject `outputPath` here). Use the message style of `ValidateForeachShape` with `"if"` substituted.

- [ ] **Step 4: Register `IfStrategy`**

In `SwitchyardDefinitionLoader.cs`: add a `private readonly IStepShapeStrategy _ifStrategy;` field; in the constructor build it (`_ifStrategy = new IfStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);`) and insert it into `_strategies` BEFORE `_schemaStrategy`: `_strategies = new IStepShapeStrategy[] { _foreachStrategy, _ifStrategy, _schemaStrategy };`.

- [ ] **Step 5: Run the filtered test, then the full suite**

Run: `dotnet test Switchyard.sln --filter LoaderIfTests` → PASS (true runs body + continues; false skips + continues; non-bool → Terminated).
Run: `dotnet test Switchyard.sln` → PASS, all green, no regressions.

- [ ] **Step 6: Add the `if` validation-rejection tests**

Add to `LoaderIfTests.cs` (or a `LoaderIfValidationTests.cs`) via a `BuildLoader`-and-`Load` pattern like `LoaderForeachValidationTests`: reject a wrong `stepType`, an empty `if`, an empty `do`, a nested container in the body, and body routing that escapes the `if`. Run them; then the full suite.

- [ ] **Step 7: Commit**

```bash
git add src/Switchyard.Workflows/Loading/Shapes/IfStrategy.cs src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderIf*.cs
git commit -m "feat: if control-structure loader port (then-only, terminate-on-non-bool)"
```

---

### Task 3: `WhileStrategy`

**Files:**
- Create: `src/Switchyard.Workflows/Loading/Shapes/WhileStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (register)
- Test: `src/Switchyard.Workflows.Tests/LoaderWhileTests.cs`

**Interfaces:**
- Consumes: everything Task 2's `IfStrategy` uses; `StepDefinition.While`.
- Produces: `internal sealed class WhileStrategy(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider, IServiceProviderIsService) : IStepShapeStrategy` — identical to `IfStrategy` except `WorkflowStep<While>`, `step.While`, the `"while"` marker, and diagnostic wording.

- [ ] **Step 1: Write the failing test**

```csharp
using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Loading;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class LoaderWhileTests
{
    private const string WhileJson = """
    {
      "id": "counter", "version": 1,
      "inputLanguage": "jmespath",
      "steps": [
        { "id": "loop", "stepType": "while", "while": "count < `3`",
          "do": [ { "id": "inc", "stepType": "IncrementCountStep", "inputPath": "@", "outputPath": "$" } ],
          "next": "done" },
        { "id": "done", "stepType": "AfterLoopStep" }
      ]
    }
    """;

    [Fact]
    public async Task While_loops_until_a_data_mutating_body_flips_the_predicate()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<IncrementCountStep>();
        services.AddTransient<AfterLoopStep>();
        var provider = services.BuildServiceProvider();
        var loader = LoaderTestHarness.BuildLoader(provider,
            ("IncrementCountStep", typeof(IncrementCountStep)), ("AfterLoopStep", typeof(AfterLoopStep)));
        var definition = loader.Load(WhileJson);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JObject { ["count"] = 0 };
            var wfId = await host.StartWorkflow("counter", data);
            var instance = await LoaderTestHarness.WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(15));
            instance.Status.Should().Be(WorkflowStatus.Complete);
            ((JObject)instance.Data)["count"]!.Value<int>().Should().Be(3); // body ran exactly 3x then predicate false
            sink.Recorded.Should().Contain("__after__");
        }
        finally { host.Stop(); }
    }
}

// A Data-mutating body step: reads {count}, writes {count+1} back to Data root, so the while predicate changes.
public sealed class CountDto { public int Count { get; set; } }
public sealed class IncrementCountStep : Switchyard.Workflows.Steps.SchemaStep<CountDto, CountDto>
{
    private readonly IItemSink _sink;
    public IncrementCountStep(IItemSink sink) => _sink = sink;
    protected override Task<CountDto> Execute(CountDto input, WorkflowCore.Interface.IStepExecutionContext ctx)
    {
        _sink.Record("tick");
        return Task.FromResult(new CountDto { Count = input.Count + 1 });
    }
}
```

Note the body step is a plain `SchemaStep` that BINDS from `Data` (`inputPath: "@"` — whole document as `CountDto`) and WRITES to `Data` (`outputPath: "$"` — merge at root). This is what makes `while` terminate: each iteration mutates `count`, and the re-evaluated predicate eventually goes false. If `IncrementCountStep`/`CountDto` collide with existing test types, rename them.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test Switchyard.sln --filter LoaderWhileTests`
Expected: FAIL — `while` is unhandled.

- [ ] **Step 3: Write `WhileStrategy`**

Copy `IfStrategy` (Task 2), substituting: `Handles` → `step.While is not null`; `WorkflowStep<While>`; `step.While` as the predicate; `(Expression<Func<While, bool>>)(x => x.Condition)`; the `"while"` marker in `ValidateWhileShape`; and `"while"` in the `next`-error message. `ErrorBehavior=Terminate` stays. Body steps are plain (no overrides), exactly as `if`.

- [ ] **Step 4: Register `WhileStrategy`**

In `SwitchyardDefinitionLoader.cs`: add `_whileStrategy`, build it in the constructor, and insert it into `_strategies` before the fallback: `_strategies = new IStepShapeStrategy[] { _foreachStrategy, _ifStrategy, _whileStrategy, _schemaStrategy };`.

- [ ] **Step 5: Run the filtered test, then the full suite**

Run: `dotnet test Switchyard.sln --filter LoaderWhileTests` → PASS (loops 3x, `count==3`, terminates, continues to `next`).
Run: `dotnet test Switchyard.sln` → PASS, all green, no regressions.

- [ ] **Step 6: Add a `while` terminate-on-non-bool test + validation rejections**

Add a test: a `while` predicate resolving to a non-bool (e.g. `while: "count"` with `count` a number) ends the instance `Terminated`. Plus the shape rejections (wrong `stepType`, empty `while`, empty `do`, nested container, escaping body routing), mirroring the `if` set. Run them; then the full suite.

- [ ] **Step 7: Commit**

```bash
git add src/Switchyard.Workflows/Loading/Shapes/WhileStrategy.cs src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderWhile*.cs
git commit -m "feat: while control-structure loader port (unbounded, data-mutating body, terminate-on-non-bool)"
```

---

## Self-Review

- **Spec coverage:** §strategies → Tasks 2/3 (`IfStrategy`/`WhileStrategy`); §predicate (delegate + terminate-on-non-bool) → Task 1 (`PredicateCondition`) + the `ErrorBehavior=Terminate` in Build; §schema (`if`/`while` fields, marker) → Task 1 POCO + the `ValidateIf/WhileShape` marker checks; §shared body-routing → Task 1 (`ContainerBodyRouting`); §testing (JMESPath-bool, if true/false, while loop-exit, terminate, validations, 93 green) → across all three tasks. §out-of-scope respected (no else, no bounded-while, leaf-only, no container onError).
- **Refinement flagged:** the spec said `ContainerBodyRouting` is "used by all three container strategies"; the plan makes it orchestrator-owned (the loader calls it once after the `ValidateDefinition` pass) — same validation, correct single-owner home, avoids 3× redundant runs. Diagnostic strings for foreach are byte-preserved via the `kind`-word substitution (Task 1 Step 2), gated by the existing foreach routing tests.
- **Placeholder scan:** no TBDs. Test tasks give real code; Task 2/3 instruct reconciling the `LoaderTestHarness`/`BuildLoader` helper against what the foreach tests on `main` actually expose (rather than inventing one) — a named reconciliation, not a placeholder.
- **Type consistency:** `PredicateCondition.ToBool`/`BuildSource`, `ContainerBodyRouting.Validate`, `StepDefinition.If`/`While`, `IfStrategy`/`WhileStrategy` (ctor deps + interface), and `SchemaStepBuilder.BuildStep`'s existing signature are used identically across tasks. `WorkflowStep<If>`/`<While>`, `If.Condition`/`While.Condition` (bool), `WorkflowErrorHandling.Terminate`, `MemberMapParameter`, `ValueOutcome` match the verified workflow-core 3.14.0 surface.
- **The `outputPath`-on-body divergence from foreach** is called out in Task 2 Step 3: foreach bodies reject `outputPath` (side-effect-only), but `if`/`while` bodies ALLOW it (they bind and write `Data`) — a real, intentional difference the implementer must not copy verbatim from `ValidateForeachShape`.
