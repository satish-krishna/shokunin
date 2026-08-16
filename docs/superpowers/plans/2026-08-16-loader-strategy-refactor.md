# Loader Strategy Refactor Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Restructure `SwitchyardDefinitionLoader` (1317 lines of private static methods) into a shape-agnostic orchestrator over per-shape strategies, so each future control-structure port is a self-contained unit — without changing any behavior.

**Architecture:** Extract the cross-cutting helpers, then the shared SchemaStep-building core, then introduce `IStepShapeStrategy` + `LoadContext` + `SchemaStepStrategy`/`ForeachStrategy`, then slim `Load` to a fixed loop that never names a shape. Methods MOVE VERBATIM; only their location and (later) signatures change.

**Tech Stack:** .NET 10, C#, WorkflowCore 3.14.0, Newtonsoft `JObject`, xUnit + FluentAssertions.

**Spec:** `docs/superpowers/specs/2026-08-16-loader-strategy-refactor-design.md` — read it alongside this plan.

## Global Constraints

- **THIS IS A PURE BEHAVIOR-PRESERVING REFACTOR — NOT A FEATURE.** There is no "write a failing test first." The **93 existing tests are the net.** Each task's gate is `dotnet test Switchyard.sln` staying **GREEN with ZERO changes to any test file.** A test that needs *editing* to pass means behavior changed — **STOP and investigate; never edit a test to make it pass.**
- **Methods move VERBATIM** — bodies unchanged. Only the containing class/file and (in later tasks) the parameter list change. Do not "improve," rename, or reformat a moved body; a diff that changes logic inside a moved method is out of scope.
- **Diagnostic messages and validation ORDERING are preserved exactly** — messages are asserted by tests, and ordering decides which message wins.
- **`Load` signature and the loader's public constructor are UNCHANGED** (zero consumer impact). New types are `internal`.
- No fork of workflow-core; no DLINQ / `WorkflowCore.DSL` / `System.Linq.Dynamic.Core`.
- Build/test: `dotnet test Switchyard.sln` (SDK pinned by `global.json`).
- **`main` is protection-locked** — land via PR. Branch: `refactor/loader-strategies`.
- **The LSP in this environment emits phantom cross-branch errors** (e.g. a `ProgrammaticForEachTests.cs` not on this branch). Trust `dotnet build`/`dotnet test`, never the LSP; verify a suspicious duplicate-type error with `git ls-files` before acting.

### Current method inventory (in `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`)

`Load` (~207), `BuildStep` (~348), `BuildForeachStep` (~429), `ValidateForeachShape` (~521), `ValidateForeachBodyRouting` (~607), `ApplyOnError` (~754), `ParseOnExhausted` (~831), `BuildBranchOutcomes` (~868), `AddConstantInput` (~957), `AddConstantObjectInput` (~976), `ValidateStepConstructible` (~1023), `ValidateRoutingShape` (~1056), `ValidateOutputPathSyntax` (~1102), `ValidateEnumExhaustiveness` (~1171), `AppendUnmatchedOutcomeGuards` (~1270), plus the `PendingUnmatchedOutcomeGuard` record. Line numbers drift as tasks land — locate by name.

---

### Task 1: Extract the cross-cutting helper classes

Pure relocation of the shape-independent static utilities. No signature changes.

**Files:**
- Create: `src/Switchyard.Workflows/Loading/StepInputs.cs`
- Create: `src/Switchyard.Workflows/Loading/OnErrorApplier.cs`
- Create: `src/Switchyard.Workflows/Loading/StepValidation.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`

**Interfaces:**
- Produces: `internal static class StepInputs { AddConstantInput(WorkflowStep, Type, string?, string?); AddConstantObjectInput(WorkflowStep, Type, string, object); }` — wait: use the EXACT current signatures of `AddConstantInput`/`AddConstantObjectInput` (copy them verbatim from the loader). Same for `OnErrorApplier.ApplyOnError(...)` / `OnErrorApplier.ParseOnExhausted(...)` and `StepValidation.ValidateStepConstructible(...)` / `StepValidation.ValidateOutputPathSyntax(...)` — verbatim signatures.

- [ ] **Step 1: Move `AddConstantInput` and `AddConstantObjectInput` into `StepInputs.cs`**

Create `StepInputs.cs` as `namespace Switchyard.Workflows.Loading; internal static class StepInputs { ... }`. Cut the two methods (`AddConstantInput`, `AddConstantObjectInput`) verbatim from the loader and paste them as `internal static` members of `StepInputs`. Add the usings the bodies need (`System`, `System.Linq.Expressions`, `WorkflowCore.Models`). In the loader, replace every call `AddConstantInput(` / `AddConstantObjectInput(` with `StepInputs.AddConstantInput(` / `StepInputs.AddConstantObjectInput(`.

- [ ] **Step 2: Move `ApplyOnError` and `ParseOnExhausted` into `OnErrorApplier.cs`**

Same move into `internal static class OnErrorApplier`. Cut both methods verbatim; add usings (`System`, `WorkflowCore.Models`, `Switchyard.Workflows.ErrorHandling`). Update the loader's call site(s) to `OnErrorApplier.ApplyOnError(...)`. (`ParseOnExhausted` is called only by `ApplyOnError`, so it moves with it and its call site is internal to `OnErrorApplier`.)

- [ ] **Step 3: Move `ValidateStepConstructible` and `ValidateOutputPathSyntax` into `StepValidation.cs`**

Same move into `internal static class StepValidation`. Cut both verbatim; add usings (`System`, `WorkflowCore.Models`, `Switchyard.Workflows.Paths`). Update the loader's call sites to `StepValidation.ValidateStepConstructible(...)` / `StepValidation.ValidateOutputPathSyntax(...)`.

- [ ] **Step 4: Run the full suite — must be GREEN and UNCHANGED**

Run: `dotnet test Switchyard.sln`
Expected: PASS, all 93 tests, **zero test files modified.** If anything fails or a test needed editing → STOP: a verbatim move should never change behavior; find what the move altered (a missed call site, a changed access modifier, a dropped using).

- [ ] **Step 5: Commit**

```bash
git add src/Switchyard.Workflows/Loading/
git commit -m "refactor: extract StepInputs, OnErrorApplier, StepValidation helpers (verbatim move)"
```

---

### Task 2: Extract the shared `SchemaStepBuilder`

`BuildStep` (leaf/branch builder) is used by BOTH top-level non-foreach steps AND foreach body steps (inside `BuildForeachStep`). It is shared infrastructure, so it moves to its own helper that both callers use — not into a strategy.

**Files:**
- Create: `src/Switchyard.Workflows/Loading/SchemaStepBuilder.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`

**Interfaces:**
- Produces: `internal static class SchemaStepBuilder` holding `BuildStep`, `BuildBranchOutcomes`, `ValidateEnumExhaustiveness`, `ValidateRoutingShape` — moved verbatim, with their CURRENT signatures unchanged. `BuildStep` still `returns WorkflowStep` and takes its current parameter list.

- [ ] **Step 1: Move the four methods into `SchemaStepBuilder.cs`**

Create `internal static class SchemaStepBuilder`. Cut `BuildStep`, `BuildBranchOutcomes`, `ValidateEnumExhaustiveness`, and `ValidateRoutingShape` verbatim from the loader into it. These call `StepInputs.*`, `OnErrorApplier.*`, `StepValidation.*` (Task 1) — keep those qualified calls. Add all usings the four bodies need (`System`, `System.Collections.Generic`, `System.Linq`, `System.Linq.Expressions`, `Newtonsoft.Json.Linq`, `WorkflowCore.Models`, `Switchyard.Workflows.Binding`, `Switchyard.Workflows.Schemas`, `Switchyard.Workflows.Steps`).

**First, extract the guard record.** `BuildBranchOutcomes` references the `PendingUnmatchedOutcomeGuard` record, which is currently a `private sealed record` nested in the loader — and `LoadContext`/`ForeachStrategy` (Task 3) will reference it too. Move it VERBATIM to a top-level `internal sealed record` in its own file `src/Switchyard.Workflows/Loading/PendingUnmatchedOutcomeGuard.cs` (same record definition, `internal` not `private`, no longer nested). Update its references in the loader's `AppendUnmatchedOutcomeGuards` and in the moved `SchemaStepBuilder.BuildBranchOutcomes`. This is distinct from the existing untouched `UnmatchedOutcomeGuardStep.cs` (the synthetic step body).

- [ ] **Step 2: Update the two call sites to `SchemaStepBuilder.BuildStep`**

In the loader's `Load` build loop, the non-foreach branch calls `BuildStep(...)` → `SchemaStepBuilder.BuildStep(...)` (same args). In `BuildForeachStep` (still in the loader for now), the body-step loop calls `BuildStep(...)` → `SchemaStepBuilder.BuildStep(...)` (same args). Confirm via grep that these are the only two call sites.

- [ ] **Step 3: Run the full suite — GREEN and UNCHANGED**

Run: `dotnet test Switchyard.sln`
Expected: PASS, all 93, zero test edits. STOP on any failure.

- [ ] **Step 4: Commit**

```bash
git add src/Switchyard.Workflows/Loading/
git commit -m "refactor: extract shared SchemaStepBuilder (leaf/branch build core, verbatim move)"
```

---

### Task 3: Introduce `IStepShapeStrategy`, `LoadContext`, and the two strategies

Create the strategy layer and route the loader's dispatch through it, threading a `LoadContext`. Dispatch may stay an explicit foreach-vs-fallback branch here; Task 4 makes it fully generic.

**Files:**
- Create: `src/Switchyard.Workflows/Loading/LoadContext.cs`
- Create: `src/Switchyard.Workflows/Loading/Shapes/IStepShapeStrategy.cs`
- Create: `src/Switchyard.Workflows/Loading/Shapes/ForeachStrategy.cs`
- Create: `src/Switchyard.Workflows/Loading/Shapes/SchemaStepStrategy.cs`
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`

**Interfaces:**
- Consumes: `SchemaStepBuilder` (Task 2), `StepInputs`/`OnErrorApplier`/`StepValidation` (Task 1).
- Produces:
  - `internal sealed class LoadContext` with `init`-only props: `string WorkflowId`, `int WorkflowVersion`, `IPathBinder Binder`, `IReadOnlyDictionary<string,int> IdsByStringId`, `WorkflowDefinition Definition`, `List<PendingUnmatchedOutcomeGuard> PendingGuards`, `SwitchyardDefinition Parsed`.
  - `internal interface IStepShapeStrategy { bool Handles(StepDefinition step); IEnumerable<StepDefinition> ChildSteps(StepDefinition step); void ValidateDefinition(LoadContext ctx); void Build(StepDefinition step, LoadContext ctx); }`.
  - `internal sealed class ForeachStrategy(IStepTypeRegistry stepTypes, IStepErrorPolicyStore errorPolicyStore, IStepSchemaProvider schemaProvider, IServiceProviderIsService spis) : IStepShapeStrategy`.
  - `internal sealed class SchemaStepStrategy(IStepTypeRegistry stepTypes, IStepErrorPolicyStore errorPolicyStore, IStepSchemaProvider schemaProvider, IServiceProviderIsService spis) : IStepShapeStrategy`.

- [ ] **Step 1: Create `LoadContext.cs` and `IStepShapeStrategy.cs`**

Write the two types exactly as in the Interfaces block above. `LoadContext` needs usings `System.Collections.Generic`, `WorkflowCore.Models`, `Switchyard.Workflows.Binding`. `PendingUnmatchedOutcomeGuard` is already a top-level `internal` record (extracted in Task 2), so `LoadContext.PendingGuards` (`List<PendingUnmatchedOutcomeGuard>`) references it directly.

- [ ] **Step 2: Create `ForeachStrategy.cs`**

Move `BuildForeachStep`, `ValidateForeachShape`, and `ValidateForeachBodyRouting` verbatim out of the loader into `ForeachStrategy` as private methods. Then implement the interface:
- `Handles(step)` → `step.Foreach is not null`.
- `ChildSteps(step)` → `step.Do ?? Enumerable.Empty<StepDefinition>()`.
- `ValidateDefinition(ctx)` → `foreach (var s in ctx.Parsed.Steps) if (s.Foreach is not null) ValidateForeachShape(s, ctx.WorkflowId); ValidateForeachBodyRouting(ctx.Parsed, ctx.WorkflowId);` — this reproduces today's pre-pass-then-body-routing order exactly.
- `Build(step, ctx)` → call the (verbatim) `BuildForeachStep` logic, adapted to read `ctx.Binder`/`ctx.IdsByStringId`/`ctx.WorkflowId`/`ctx.WorkflowVersion`/`ctx.PendingGuards` and the strategy's captured `stepTypes`/`errorPolicyStore`/`schemaProvider`/`spis`, appending steps to `ctx.Definition.Steps`. The body-step build inside it calls `SchemaStepBuilder.BuildStep(...)` (as it does today), then `StepInputs.AddConstantObjectInput` for `BindsFromItem`/`OutputMode` (unchanged from today).

The ONLY changes to the moved `BuildForeachStep` body are: parameter list (raw params → `(StepDefinition step, LoadContext ctx)` + captured deps) and reading state from `ctx`/fields instead of parameters. The logic — the `Expression.Call(binder.Select)` collection wiring, `Children`, the post-loop `ValueOutcome`, the body loop — is unchanged.

- [ ] **Step 3: Create `SchemaStepStrategy.cs`**

Thin adapter over `SchemaStepBuilder`:
- `Handles(step)` → `true` (the always-true fallback; the loader lists `ForeachStrategy` before it, so foreach never reaches it).
- `ChildSteps(step)` → `Enumerable.Empty<StepDefinition>()`.
- `ValidateDefinition(ctx)` → empty body (leaf/branch validation is build-time, inside `Build`).
- `Build(step, ctx)` → `var built = SchemaStepBuilder.BuildStep(stepTypes.Resolve(step.StepType), ctx.IdsByStringId[step.Id], step, ctx.Binder, ctx.IdsByStringId, ctx.WorkflowId, ctx.WorkflowVersion, errorPolicyStore, schemaProvider, spis, ctx.PendingGuards); ctx.Definition.Steps.Add(built);` — mirroring exactly what `Load`'s non-foreach branch does today (`stepTypes.Resolve` + `BuildStep` + `Steps.Add`).

- [ ] **Step 4: Wire the loader to construct and dispatch through the strategies**

In the loader constructor, after the existing field assignments, build the strategies from the fields:
`_foreachStrategy = new ForeachStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);` and `_schemaStrategy = new SchemaStepStrategy(_stepTypes, _stepErrorPolicyStore, _schemaProvider, _serviceProviderIsService);` (store as `private readonly` fields). In `Load`: after the id-map is built, construct a `LoadContext` (with the resolved binder, the id-map, the `definition`, the `pendingGuards`, `parsed`, workflow id/version). Replace the inline foreach-shape pre-pass loop + `ValidateForeachBodyRouting(parsed, ...)` call with `_foreachStrategy.ValidateDefinition(ctx);` and `_schemaStrategy.ValidateDefinition(ctx);` (schema's is a no-op — call it for symmetry). Replace the build loop's `if (Foreach) BuildForeachStep(...) else { Resolve + BuildStep + Add }` with `if (step.Foreach is not null) _foreachStrategy.Build(step, ctx); else _schemaStrategy.Build(step, ctx);`. The flatten stays inline for now (Task 4 generalizes it). `AppendUnmatchedOutcomeGuards(definition, pendingGuards, parsed.Id)` stays as the finalize.

- [ ] **Step 5: Run the full suite — GREEN and UNCHANGED**

Run: `dotnet test Switchyard.sln`
Expected: PASS, all 93, zero test edits. If a message or ordering test fails, the `ValidateDefinition` ordering or a `ctx` field wiring diverged from today — STOP and reconcile.

- [ ] **Step 6: Commit**

```bash
git add src/Switchyard.Workflows/Loading/
git commit -m "refactor: introduce IStepShapeStrategy, LoadContext, Foreach/SchemaStep strategies"
```

---

### Task 4: Slim `Load` to a shape-agnostic loop

Remove the last `if (Foreach)` branches so the orchestrator names no shape.

**Files:**
- Modify: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`

**Interfaces:**
- Consumes: the strategies and `LoadContext` from Task 3.

- [ ] **Step 1: Introduce the strategy list and a `StrategyFor` helper**

Add `private readonly IReadOnlyList<IStepShapeStrategy> _strategies;` set in the constructor to `new IStepShapeStrategy[] { _foreachStrategy, _schemaStrategy }` (foreach FIRST — order is the precedence; `SchemaStepStrategy.Handles` is always true). Add `private IStepShapeStrategy StrategyFor(StepDefinition step) => _strategies.First(s => s.Handles(step));`.

- [ ] **Step 2: Generalize the flatten**

Replace the inline flatten (`foreach (var top in parsed.Steps) { flat.Add(top); if (top.Foreach is not null) foreach (body in top.Do ...) flat.Add(body); }`) with:
```csharp
var flat = new List<StepDefinition>();
foreach (var top in parsed.Steps)
{
    flat.Add(top);
    flat.AddRange(StrategyFor(top).ChildSteps(top));
}
```
The empty-id / duplicate-id checks over `flat` are unchanged (shape-independent).

- [ ] **Step 3: Generalize the validate-definition pass and the build loop**

Replace the two explicit `_foreachStrategy.ValidateDefinition(ctx); _schemaStrategy.ValidateDefinition(ctx);` calls with `foreach (var strategy in _strategies) strategy.ValidateDefinition(ctx);`. Replace the build loop's `if (step.Foreach is not null) _foreachStrategy.Build(...) else _schemaStrategy.Build(...)` with `foreach (var step in parsed.Steps) StrategyFor(step).Build(step, ctx);`. `AppendUnmatchedOutcomeGuards` finalize stays.

- [ ] **Step 4: Confirm the orchestrator names no shape**

Grep `SwitchyardDefinitionLoader.cs` for `Foreach` and `.Do` — the only remaining references should be incidental (none in dispatch/flatten/validation control flow). The orchestrator should read: parse → validate id/steps → resolve binder → flatten via `ChildSteps` → id-map + uniqueness → build `LoadContext` → `ValidateDefinition` over `_strategies` → `Build` over steps via `StrategyFor` → `AppendUnmatchedOutcomeGuards` → return.

- [ ] **Step 5: Run the full suite — GREEN and UNCHANGED**

Run: `dotnet test Switchyard.sln`
Expected: PASS, all 93, zero test edits. STOP on any failure.

- [ ] **Step 6: Commit**

```bash
git add src/Switchyard.Workflows/Loading/
git commit -m "refactor: slim Load to a shape-agnostic strategy loop"
```

---

## Self-Review

- **Spec coverage:** §strategy contract (`Handles`/`ChildSteps`/`ValidateDefinition`/`Build`) → Task 3 (interface) + Task 4 (generic dispatch); §`LoadContext` → Task 3; §shared infrastructure (`StepInputs`/`OnErrorApplier`/`StepValidation`) → Task 1, plus the shared `SchemaStepBuilder` → Task 2 (a spec-implied unit: the spec's `SchemaStepStrategy` "leaf+branch" logic is shared with foreach bodies, so it is a helper both strategies call — noted here as a faithful refinement of the spec's file layout); §orchestrator flow (shape-agnostic loop) → Task 4; §behavior preservation (93 tests unchanged, ordering/messages verbatim, `Load`/ctor signatures unchanged) → the gate on every task. §out-of-scope items are respected (no behavior change, no leaf/branch split, no consumer DI change).
- **Placeholder scan:** no TBDs. Bodies are moved verbatim rather than reproduced — deliberate for a refactor (reproducing a 1317-line file's method bodies would invite transcription drift; the instruction is "cut and paste unchanged," which is safer than "retype"). Every move names the exact methods and the exact call-site updates.
- **Type consistency:** `IStepShapeStrategy` (4 methods), `LoadContext` (7 props), `StepInputs`/`OnErrorApplier`/`StepValidation`/`SchemaStepBuilder` (static helpers), `ForeachStrategy`/`SchemaStepStrategy` (ctor deps + interface) are named identically across tasks. `SchemaStepBuilder.BuildStep`'s current signature is reused by both `SchemaStepStrategy.Build` and `ForeachStrategy`'s body loop.
- **The one structural refinement to flag at review:** the spec's file layout implied `SchemaStepStrategy.cs` owns the leaf/branch build logic; because foreach body steps also use it, that logic lives in a shared `SchemaStepBuilder` (Task 2) and `SchemaStepStrategy` is a thin adapter over it. Same decomposition, one shared helper — strictly more DRY, and it avoids a strategy-to-strategy call.
