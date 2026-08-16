# `parallel` Loader Port Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add the `parallel` control structure to the loader as an `IStepShapeStrategy` — a multi-branch container that fans out N concurrent branches via the stock `Sequence` primitive, with side-effect-only branch steps.

**Architecture:** `ParallelStrategy` mirrors the existing container strategies but is multi-branch: a `WorkflowStep<Sequence>` whose `Children` list holds each branch's first step id (the stock fan-out — verified: `ExecutionResultProcessor` spawns a pointer per branchValue×child, so N children = N concurrent branches). Branch steps are plain `SchemaStep`s bound from `Data` with `OutputMode=Discarded` (side-effect-only, race-free). `ContainerBodyRouting` is extended to treat each branch as its own routing scope.

**Tech Stack:** .NET 10, C#, WorkflowCore 3.14.0 (stock `WorkflowCore.Primitives.Sequence`), Newtonsoft `JObject`, xUnit + FluentAssertions.

**Spec:** `docs/superpowers/specs/2026-08-16-parallel-port-design.md` — read it alongside this plan.

## Global Constraints

- **Additive on the strategy layer.** One `ParallelStrategy`, inserted into `_strategies` BEFORE the always-true `SchemaStepStrategy` fallback. Branches are leaf-only, so the single-level `ChildSteps` flatten is untouched.
- **Reuse stock primitives; never fork.** `WorkflowCore.Primitives.Sequence`, wired via public model types only. No DLINQ / `WorkflowCore.DSL`.
- **Side-effect-only branches.** Branch steps bind `Data` (read-only) and are `OutputMode=Discarded` — NO `BindsFromItem` (they are not item-mode), NO write-back. Concurrent reads of an unmutated JObject are safe.
- **The existing 114 tests stay green** with ZERO test edits. The `ContainerBodyRouting` extension MUST keep the foreach/if/while single-`Do` diagnostics byte-identical (asserted by `LoaderForeachValidationTests`/`LoaderIfValidationTests`/`LoaderWhileTests`). A test that needs editing = behavior changed = STOP.
- Build/test: `dotnet test Switchyard.sln`. `main` protection-locked (PR). Branch: `feat/while-if-ports` (same as while/if; PR #6). The LSP emits phantom cross-branch errors (a `ProgrammaticForEachTests.cs` NOT on this branch) — trust `dotnet build`/`dotnet test`, verify with `git ls-files`.

### Reference: the template and the current wiring

`src/Switchyard.Workflows/Loading/Shapes/IfStrategy.cs` (and `ForeachStrategy.cs`) are the container-strategy template. The loader builds strategies at `SwitchyardDefinitionLoader.cs:201-209` — `_strategies = new IStepShapeStrategy[] { _foreachStrategy, _ifStrategy, _whileStrategy, _schemaStrategy }`. `SchemaStepBuilder.BuildStep(bodyType, idsByStringId[bodyDef.Id], bodyDef, resolvedBinder, idsByStringId, workflowId, workflowVersion, errorPolicyStore, schemaProvider, spis, pendingGuards)` builds a body step; `StepInputs.AddConstantObjectInput(step, type, nameof(SchemaStep<object,object>.OutputMode), SchemaStepOutputMode.Discarded)` wires the discarded output. `ContainerBodyRouting.Validate(parsed, workflowId)` is called once by the loader after the `ValidateDefinition` pass.

### Test-scaffolding rulings (from the while/if work)

No shared `LoaderTestHarness`/`AfterLoopStep`/`Unit` exist on main. Use PER-FILE PRIVATE `BuildLoader`/`WaitForCompletionOrTimeout` (copy from `LoaderIfTests.cs`/`LoaderForeachTests.cs`, which build `new StepTypeRegistry(dict)` + the 5-arg `SwitchyardDefinitionLoader` ctor). Reuse `IItemSink`/`ListItemSink` (SchemaStepItemModeTests.cs). Define any plain body/marker step types LOCALLY in the new test file (uniquely named to avoid collisions). Branch body steps are PLAIN `Data`-binding side-effect-only steps (e.g. a step that records to `IItemSink` that it ran) — not item-mode.

---

### Task 1: `Branches` POCO field + `ContainerBodyRouting` multi-branch extension

**Files:**
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinition.cs` (add `Branches`)
- Modify: `src/Switchyard.Workflows/Loading/ContainerBodyRouting.cs`
- Test: `src/Switchyard.Workflows.Tests/ParallelRoutingTests.cs`

**Interfaces:**
- Produces: `StepDefinition.Branches` (`[JsonProperty("branches")] List<List<StepDefinition>>?`).
- Produces (unchanged public signature): `ContainerBodyRouting.Validate(SwitchyardDefinition, string)` — now also validates parallel branch scopes.

- [ ] **Step 1: Add the POCO field**

In `SwitchyardDefinition.cs`, add to `StepDefinition` (near `Foreach`/`If`/`While`/`Do`):

```csharp
/// <summary>PARALLEL SHAPE. A list of branches, each a list of leaf steps, run concurrently.
/// Presence makes this a `parallel` container step. Each branch's steps chain among themselves
/// via `next`; branches are side-effect-only (no write-back to Data).</summary>
[JsonProperty("branches")]
public List<List<StepDefinition>>? Branches { get; set; }
```

- [ ] **Step 2: Write the failing parallel-routing tests**

Create `ParallelRoutingTests.cs`. These test `ContainerBodyRouting`'s parallel handling at `Load()` time — a parallel JSON with a routing violation must throw even though `ParallelStrategy` does not exist yet (routing runs on `parsed` before the build loop). Use a private `BuildLoader` copied from `LoaderIfTests.cs`.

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

public class ParallelRoutingTests
{
    private static SwitchyardDefinitionLoader BuildLoader()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow();
        var provider = services.BuildServiceProvider();
        var registry = new StepTypeRegistry(new System.Collections.Generic.Dictionary<string, Type>());
        return new SwitchyardDefinitionLoader(
            registry, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            provider.GetRequiredService<IServiceProviderIsService>());
    }

    [Fact]
    public void Rejects_branch_step_routing_out_of_its_branch()
    {
        // branch A's step 'a1' declares next 'b1', a step in branch B -> escape.
        var json = """
        { "id": "wf", "version": 1, "steps": [
          { "id": "par", "stepType": "parallel", "branches": [
              [ { "id": "a1", "stepType": "x", "next": "b1" } ],
              [ { "id": "b1", "stepType": "x" } ] ] }
        ] }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*a1*next*b1*branch*");
    }

    [Fact]
    public void Rejects_outside_step_routing_into_a_branch()
    {
        var json = """
        { "id": "wf", "version": 1, "steps": [
          { "id": "before", "stepType": "x", "next": "a1" },
          { "id": "par", "stepType": "parallel", "branches": [ [ { "id": "a1", "stepType": "x" } ] ] }
        ] }
        """;
        var act = () => BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*before*a1*parallel branch*");
    }
}
```

- [ ] **Step 3: Run to verify failure**

Run: `dotnet test Switchyard.sln --filter ParallelRoutingTests`
Expected: FAIL — `ContainerBodyRouting` does not yet recognize parallel branches (the violations load without throwing).

- [ ] **Step 4: Extend `ContainerBodyRouting` (byte-preserve foreach/if/while; add parallel)**

The single-`Do` logic (foreach/if/while) must stay CHARACTER-IDENTICAL. Add parallel handling alongside it. Concretely:

(a) **Gathering pass** (after the existing single-`Do` gather loop): add a parallel gather loop so each branch is its own sibling scope, keyed `kind = "parallel"`:

```csharp
foreach (var top in parsed.Steps)
{
    if (top.Branches is not { Count: > 0 })
    {
        continue;
    }

    foreach (var branch in top.Branches)
    {
        var branchIds = new HashSet<string>(branch.Select(b => b.Id), StringComparer.Ordinal);
        foreach (var branchStepId in branchIds)
        {
            allBodyIds.Add(branchStepId);
            siblingsByBodyId[branchStepId] = branchIds;   // siblings = ONLY this branch
            kindByBodyId[branchStepId] = "parallel";
        }
    }
}
```

(b) **Body -> outside** (after the existing single-`Do` loop): add a parallel loop with BRANCH-phrased messages (do NOT reuse the "do list"/"loop body" wording — that stays exclusive to foreach/if/while):

```csharp
foreach (var top in parsed.Steps)
{
    if (top.Branches is not { Count: > 0 })
    {
        continue;
    }

    foreach (var branch in top.Branches)
    {
        foreach (var branchStep in branch)
        {
            foreach (var target in new[] { branchStep.Next, branchStep.OnError?.CompensateWith })
            {
                if (string.IsNullOrEmpty(target))
                {
                    continue;
                }

                if (!siblingsByBodyId[branchStep.Id].Contains(target))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchStep.Id}' declares next/" +
                        $"compensateWith '{target}', which is not another step within the same branch " +
                        $"(parallel '{top.Id}') -- a branch step may only route to a sibling within its " +
                        "branch; routing out of the branch is not supported.");
                }
            }
        }
    }
}
```

(c) **Outside -> body:** the existing four checks already test `allBodyIds` (which now includes parallel branch steps). Make each message KIND-AWARE: when `kindByBodyId[target] == "parallel"`, throw a parallel-branch message; otherwise throw the EXISTING loop-body message VERBATIM. Introduce one local helper and use it in all four throws:

```csharp
static string IntoBodyMessage(string workflowId, string pointingStepId, string vector, string targetId, string kind) =>
    kind == "parallel"
        ? $"Workflow '{workflowId}': step '{pointingStepId}' declares {vector} '{targetId}', which is a " +
          "parallel branch step -- routing into a parallel branch from outside it is not supported."
        : $"Workflow '{workflowId}': step '{pointingStepId}' declares {vector} '{targetId}', which is a " +
          $"{kind} loop body step -- routing into a loop body from outside it is not supported.";
```

Then replace the four inline `throw` bodies (next/outcome/default/compensateWith) with `throw new InvalidOperationException(IntoBodyMessage(workflowId, top.Id, "<vector>", <targetId>, kindByBodyId[<targetId>]));` — using `"next"`, `$"outcome '{matchValue}' ->"`, `"default"`, `"onError.compensateWith"` as the `<vector>` text so that for a foreach/if/while target the produced string is IDENTICAL to today's (verify each against the current message character-for-character).

- [ ] **Step 5: Run the parallel-routing tests, then the full suite**

Run: `dotnet test Switchyard.sln --filter ParallelRoutingTests` → PASS.
Run: `dotnet test Switchyard.sln` → PASS, all 114 + 2 new, ZERO edits to existing routing tests. If any `LoaderForeachValidationTests`/`LoaderIfValidationTests`/`LoaderWhileTests` routing test fails, the `IntoBodyMessage` non-parallel branch drifted from the original string — STOP and reconcile byte-for-byte.

- [ ] **Step 6: Commit**

```bash
git add src/Switchyard.Workflows/Loading/ src/Switchyard.Workflows.Tests/ParallelRoutingTests.cs
git commit -m "feat: Branches POCO field + ContainerBodyRouting multi-branch scope for parallel"
```

---

### Task 2: `ParallelStrategy`

**Files:**
- Create: `src/Switchyard.Workflows/Loading/Shapes/ParallelStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs` (register)
- Test: `src/Switchyard.Workflows.Tests/LoaderParallelTests.cs`

**Interfaces:**
- Consumes: `SchemaStepBuilder`, `StepInputs`, `SchemaStepOutputMode.Discarded`, `StepDefinition.Branches` (Task 1), `ContainerBodyRouting` (via the loader).
- Produces: `internal sealed class ParallelStrategy(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider, IServiceProviderIsService) : IStepShapeStrategy`.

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

public class LoaderParallelTests
{
    private const string ParallelJson = """
    {
      "id": "fan", "version": 1, "inputLanguage": "jmespath",
      "steps": [
        { "id": "par", "stepType": "parallel", "branches": [
            [ { "id": "b1", "stepType": "MarkStep" } ],
            [ { "id": "b2a", "stepType": "MarkStep", "next": "b2b" }, { "id": "b2b", "stepType": "MarkStep" } ]
          ], "next": "done" },
        { "id": "done", "stepType": "AfterStep" }
      ]
    }
    """;

    [Fact]
    public async Task Parallel_runs_all_branch_steps_joins_and_continues_without_mutating_data()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        var sink = new ListItemSink();
        services.AddSingleton<IItemSink>(sink);
        services.AddTransient<MarkStep>();
        services.AddTransient<AfterStep>();
        var provider = services.BuildServiceProvider();

        var loader = BuildLoader(provider, ("MarkStep", typeof(MarkStep)), ("AfterStep", typeof(AfterStep)));
        var definition = loader.Load(ParallelJson);
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var data = new JObject { ["untouched"] = "x" };
            var wfId = await host.StartWorkflow("fan", data);
            var instance = await WaitForCompletionOrTimeout(persistence, wfId, TimeSpan.FromSeconds(15));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            // all 3 branch steps ran (b1, b2a, b2b), plus the after-marker
            sink.Recorded.Where(x => x as string == "mark").Should().HaveCount(3);
            sink.Recorded.Should().Contain("__after__");
            // side-effect-only: branches did not write Data
            ((JObject)instance.Data).Properties().Select(p => p.Name).Should().Equal("untouched");
        }
        finally { host.Stop(); }
    }

    // BuildLoader + WaitForCompletionOrTimeout: copy the private helpers from LoaderIfTests.cs verbatim.
    // MarkStep: a PLAIN SchemaStep that records "mark" to the sink and returns; AfterStep records "__after__".
    // Define MarkStep/AfterStep/(a local Unit if needed) in this file, matching the plain-body pattern
    // LoaderIfTests/LoaderWhileTests established (SchemaStep<JObject, Unit>-style, NOT item-mode). Reconcile
    // against what those files actually define; reuse IItemSink/ListItemSink.
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test Switchyard.sln --filter LoaderParallelTests`
Expected: FAIL — `parallel` unhandled; the `SchemaStepStrategy` fallback tries to resolve stepType `"parallel"` and fails.

- [ ] **Step 3: Write `ParallelStrategy`**

Mirror `IfStrategy`, multi-branch:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Models;
using WorkflowCore.Primitives;

namespace Switchyard.Workflows.Loading.Shapes;

internal sealed class ParallelStrategy(
    IStepTypeRegistry stepTypes,
    IStepErrorPolicyStore errorPolicyStore,
    IStepSchemaProvider schemaProvider,
    IServiceProviderIsService spis) : IStepShapeStrategy
{
    public bool Handles(StepDefinition step) => step.Branches is not null;

    public IEnumerable<StepDefinition> ChildSteps(StepDefinition step) =>
        step.Branches?.SelectMany(b => b) ?? Enumerable.Empty<StepDefinition>();

    public void ValidateDefinition(LoadContext ctx)
    {
        foreach (var s in ctx.Parsed.Steps)
        {
            if (s.Branches is not null)
            {
                ValidateParallelShape(s, ctx.WorkflowId);
            }
        }
    }

    public void Build(StepDefinition step, LoadContext ctx)
    {
        ValidateParallelShape(step, ctx.WorkflowId);

        var container = new WorkflowStep<Sequence>
        {
            Id = ctx.IdsByStringId[step.Id],
            Name = step.Id,
            ExternalId = step.Id,
        };

        // Stock fan-out: one Child per branch (its first step). ExecutionResultProcessor spawns a
        // pointer per branchValue x child; Sequence branches with a single item, so N children = N
        // concurrent branch pointers.
        foreach (var branch in step.Branches!)
        {
            container.Children.Add(ctx.IdsByStringId[branch[0].Id]);
        }

        if (!string.IsNullOrEmpty(step.Next))
        {
            if (!ctx.IdsByStringId.TryGetValue(step.Next, out var nextIntId))
            {
                throw new InvalidOperationException(
                    $"Workflow '{ctx.WorkflowId}': parallel step '{step.Id}' declares next '{step.Next}', " +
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

        // Branch steps: plain SchemaSteps, bind-from-Data (read-only), side-effect-only (Discarded).
        foreach (var branch in step.Branches!)
        {
            foreach (var branchDef in branch)
            {
                var bodyType = stepTypes.Resolve(branchDef.StepType);
                var bodyStep = SchemaStepBuilder.BuildStep(
                    bodyType, ctx.IdsByStringId[branchDef.Id], branchDef, ctx.Binder, ctx.IdsByStringId,
                    ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards);
                StepInputs.AddConstantObjectInput(
                    bodyStep, bodyType, nameof(SchemaStep<object, object>.OutputMode), SchemaStepOutputMode.Discarded);
                ctx.Definition.Steps.Add(bodyStep);
            }
        }
    }

    private static void ValidateParallelShape(StepDefinition step, string workflowId)
    {
        if (!string.Equals(step.StepType, "parallel", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': parallel step '{step.Id}' declares stepType '{step.StepType}' " +
                "-- a parallel container's stepType must be the literal 'parallel'.");
        }

        if (step.Branches is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Workflow '{workflowId}': parallel step '{step.Id}' has no 'branches' -- a parallel must " +
                "declare at least one branch.");
        }

        foreach (var branch in step.Branches)
        {
            if (branch is not { Count: > 0 })
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId}': parallel step '{step.Id}' has an empty branch -- every " +
                    "branch must declare at least one step.");
            }

            foreach (var branchDef in branch)
            {
                if (branchDef.Foreach is not null || branchDef.If is not null
                    || branchDef.While is not null || branchDef.Branches is not null)
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchDef.Id}' declares a nested " +
                        "container -- v1 parallel branches are leaf-only.");
                }

                if (branchDef.Outcomes is { Count: > 0 } || !string.IsNullOrEmpty(branchDef.OutcomeFrom))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchDef.Id}' declares 'outcomes'/" +
                        "'outcomeFrom' -- v1 parallel branches are leaf-only (no branching inside a branch).");
                }

                if (!string.IsNullOrEmpty(branchDef.OutputPath))
                {
                    throw new InvalidOperationException(
                        $"Workflow '{workflowId}': parallel branch step '{branchDef.Id}' declares 'outputPath' " +
                        "-- v1 parallel branches are side-effect-only and must not write output back into the " +
                        "document (concurrent writes would race).");
                }
            }
        }
    }
}
```

- [ ] **Step 4: Register `ParallelStrategy`**

In `SwitchyardDefinitionLoader.cs`: add `private readonly IStepShapeStrategy _parallelStrategy;`; construct it in the ctor (`_parallelStrategy = new ParallelStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);`); insert into `_strategies` BEFORE `_schemaStrategy`: `_strategies = new IStepShapeStrategy[] { _foreachStrategy, _ifStrategy, _whileStrategy, _parallelStrategy, _schemaStrategy };`.

- [ ] **Step 5: Run the filtered test, then the full suite**

Run: `dotnet test Switchyard.sln --filter LoaderParallelTests` → PASS (all 3 branch steps ran, joined, continued to `next`, `Data` unmutated).
Run: `dotnet test Switchyard.sln` → PASS, all green, no regressions.

- [ ] **Step 6: Add the parallel validation-rejection tests**

Add to `LoaderParallelTests.cs` (or a `LoaderParallelValidationTests.cs`) via `BuildLoader`+`Load`: reject a wrong `stepType`, empty `branches`, an empty branch, a branch step with a nested container / `outcomes` / `outputPath`. (Branch-routing rejections are already covered by Task 1's `ParallelRoutingTests`.) Run them; then the full suite.

- [ ] **Step 7: Commit**

```bash
git add src/Switchyard.Workflows/Loading/Shapes/ParallelStrategy.cs src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs src/Switchyard.Workflows.Tests/LoaderParallel*.cs
git commit -m "feat: parallel control-structure loader port (multi-branch fan-out, side-effect-only branches)"
```

---

## Self-Review

- **Spec coverage:** §schema (`branches` field, marker) → Task 1 POCO + Task 2 `ValidateParallelShape`; §strategy (Handles/ChildSteps/Build, Sequence + multi-Children + Discarded branches) → Task 2; §ContainerBodyRouting multi-branch → Task 1; §testing (fan-out, side-effect-only, multi-step branch, validation rejections, routing) → Tasks 1-2; §out-of-scope respected (no write-back, leaf-only, no timer primitives).
- **Placeholder scan:** no TBDs. Task 2's test names the plain body/marker step types it needs and instructs reconciling `BuildLoader`/plain-step patterns against `LoaderIfTests.cs`/`LoaderWhileTests.cs` (real files) rather than inventing helpers — a named reconciliation, not a placeholder.
- **Type consistency:** `StepDefinition.Branches` (`List<List<StepDefinition>>?`), `ParallelStrategy` (ctor deps + interface), `SchemaStepBuilder.BuildStep`'s existing signature, `StepInputs.AddConstantObjectInput`, `SchemaStepOutputMode.Discarded`, and `ContainerBodyRouting.Validate` are used identically across tasks. `WorkflowStep<Sequence>`, `Sequence.Children`, `ValueOutcome`, and the `_strategies` insertion match the verified workflow-core 3.14.0 surface and the current loader wiring (`:201-209`).
- **The behavior-preservation trap** (Task 1 Step 4): the `IntoBodyMessage` helper's non-parallel branch MUST reproduce the existing foreach/if/while "loop body" messages character-for-character; the existing routing tests are the gate. This is the one place the task can silently regress prior diagnostics.
