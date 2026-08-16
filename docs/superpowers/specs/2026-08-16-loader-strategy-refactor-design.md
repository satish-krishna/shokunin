# Loader Strategy Refactor — Design

**Status:** Approved design, pre-implementation
**Date:** 2026-08-16
**Branch:** `refactor/loader-strategies` (off `main` at `9764467`, which includes the merged foreach loader port, PR #4)

## Purpose

`SwitchyardDefinitionLoader` is one 1317-line class of private static methods. It works, but every control-structure port (`while`/`parallel`/`if`/`delay`/`schedule`/`recur` are committed follow-ons) adds another build method and validation, and the class only grows. This refactors it into a strategy-per-step-shape structure so each future port is a new, self-contained unit rather than more surface area on one class — WITHOUT changing any behavior.

This is a **pure behavior-preserving refactor.** The `Load` method signature and the loader's public constructor are unchanged; there is zero consumer impact. The 93 existing tests are the safety net and must pass unchanged.

## Scope decisions (settled during brainstorming)

1. **Strategy per step shape**, with the orchestrator holding ZERO shape knowledge. Every point where `Load` currently special-cases a shape — id-flatten (`if Foreach: add Do bodies`), the foreach-shape pre-pass, and `ValidateForeachBodyRouting` — becomes a strategy contribution (`ChildSteps`, `ValidateDefinition`) the orchestrator invokes generically. Only genuinely shape-INDEPENDENT machinery (binder resolution, id-uniqueness checks, the guard finalize-pass) stays in the orchestrator. This is the difference between a strategy pattern that actually delivers open/closed and one that just relocates the per-shape `if`-ladder into a dispatch table while leaving the orchestrator shape-aware.
2. **Two strategies now, not three.** Leaf and branch share a single code path today (`BuildStep`, which internally decides leaf-vs-branch via `ValidateRoutingShape`). Splitting them — or introducing an "exactly one strategy handles this step" ambiguity check — would relocate or reword the existing "declares both outcomes and next" diagnostic and change which error fires first. So the faithful decomposition is `SchemaStepStrategy` (leaf + branch, = today's `BuildStep`/`BuildBranchOutcomes` path) and `ForeachStrategy` (= today's `BuildForeachStep`/`ValidateForeachShape`). Future container shapes (`while`/`parallel`/`if`/…) each get their own strategy alongside `ForeachStrategy`.
3. **Strategies are `internal`, loader-owned — not DI-registered.** The loader builds its strategy list in its constructor from its existing injected fields. No consumer re-wiring; the future shapes are our ports, not consumer-pluggable — consumer-pluggable strategies would be YAGNI.
4. **Validation timing is preserved exactly.** The strategy extraction changes WHERE code lives (which class/file), never WHEN a validation runs. The compensateWith work proved diagnostic precedence is observable behavior, so the current sequence — including the deliberately redundant foreach-shape pre-pass — is preserved verbatim.

## The strategy contract

The interface is deliberately shaped so the orchestrator has ZERO shape knowledge — no `Foreach is not null`, no shape-named method calls. Every place `Load` currently special-cases a shape (id-flatten, the foreach-shape pre-pass, `ValidateForeachBodyRouting`) becomes a strategy contribution the orchestrator invokes generically over its strategy list. That is what makes it actually open/closed: adding `while`/`parallel`/`if` never edits the orchestrator.

```csharp
internal interface IStepShapeStrategy
{
    // Shape detection. Dispatch is ordered first-match; SchemaStepStrategy is the always-true fallback.
    bool Handles(StepDefinition step);

    // Nested body step definitions this shape contributes to the flat id space.
    // Empty for leaf/branch; the `Do` body for container shapes (foreach, later while/parallel/if).
    IEnumerable<StepDefinition> ChildSteps(StepDefinition step);

    // Whole-definition / pre-build validations this shape OWNS, run once before the build loop.
    // Empty for SchemaStepStrategy. ForeachStrategy: per-foreach shape checks, then body-routing.
    void ValidateDefinition(LoadContext ctx);

    // Builds one step (SchemaStep leaf/branch) or many (foreach = container + body steps),
    // appending to ctx.Definition.Steps, running its build-time validation, and registering any
    // PendingUnmatchedOutcomeGuard into ctx.
    void Build(StepDefinition step, LoadContext ctx);
}
```

- **`SchemaStepStrategy`** — `Handles` returns true for any non-foreach step (the fallback); `ChildSteps` is empty; `ValidateDefinition` is empty (its validation is build-time); `Build` preserves today's `BuildStep` logic exactly: `ValidateRoutingShape` (the leaf-vs-branch decision and the "both outcomes and next" rejection), then leaf null-matching outcome or `BuildBranchOutcomes` (+ `ValidateEnumExhaustiveness`, + pending-guard registration).
- **`ForeachStrategy`** — `Handles` returns `step.Foreach is not null`; `ChildSteps` returns the `Do` body; `ValidateDefinition` runs today's foreach-shape pre-pass (per foreach step) then `ValidateForeachBodyRouting`, in that order; `Build` is today's `BuildForeachStep`.
- Dispatch: the orchestrator picks the first strategy whose `Handles` is true (foreach precedes the fallback). No new ambiguity mechanism — the existing mutual-exclusion checks stay exactly where they run today (inside `SchemaStepStrategy.Build` / `ForeachStrategy.ValidateDefinition`).

**The two traps, handled without shape-aware orchestration:**

- **Guard two-phase:** `Build` only *registers* a `PendingUnmatchedOutcomeGuard` into `ctx.PendingGuards`. The orchestrator runs the finalize-pass (`AppendUnmatchedOutcomeGuards`) after every strategy has built, exactly as `Load` does today. No `Finalize` hook on the interface — the registration-into-context pattern covers it.
- **Whole-definition validation** (`ValidateForeachBodyRouting`) and **body-flattening** are NOT orchestrator-hard-wired: they are strategy contributions (`ValidateDefinition` and `ChildSteps`) the orchestrator invokes generically. `id`-uniqueness/empty-id checks over the flattened list stay orchestrator-owned (they are shape-independent).

## `LoadContext` — replaces the ~11-parameter threading

A per-`Load` state object, passed to every strategy call, replacing the long parameter lists on `BuildStep`/`BuildForeachStep`/etc.

```csharp
internal sealed class LoadContext
{
    public string WorkflowId { get; init; }
    public int WorkflowVersion { get; init; }
    public IPathBinder Binder { get; init; }                              // resolved once per Load
    public IReadOnlyDictionary<string, int> IdsByStringId { get; init; }  // the flattened string->int map
    public WorkflowDefinition Definition { get; init; }                   // strategies append their steps here
    public List<PendingUnmatchedOutcomeGuard> PendingGuards { get; init; }
    public SwitchyardDefinition Parsed { get; init; }                     // for whole-def validation
}
```

Stable dependencies (`IStepTypeRegistry`, `IStepErrorPolicyStore`, `IStepSchemaProvider`, `IServiceProviderIsService`) are captured by the strategies at construction (from the loader's fields), not carried in `LoadContext` — only the per-`Load`-varying state lives in the context.

## Shared infrastructure (helpers, not strategies)

Extracted to focused internal helpers that strategies call — moved out of the loader class, logic unchanged:

- **`StepInputs`** — `AddConstantInput` / `AddConstantObjectInput` (the constant-Input wiring every step needs).
- **`OnErrorApplier`** — `ApplyOnError` / `ParseOnExhausted`. Per-step and orthogonal to shape, but *which* step it applies to is shape-dependent, so strategies invoke it at the same call sites they do today — it is NOT blanket-applied by the orchestrator.
- **`StepValidation`** — `ValidateStepConstructible` / `ValidateOutputPathSyntax` (shared per-step checks), called at the same points they run today.

Orchestrator-owned, because they are genuinely shape-INDEPENDENT: binder resolution, the id-uniqueness/empty-id checks over the flattened list, the flatten *loop* itself (which asks each step's strategy for `ChildSteps` — the loop is generic; only the child-contribution is shape-specific), the generic `ValidateDefinition` pass, and the guard finalize-pass (`AppendUnmatchedOutcomeGuards`, reading the `ctx.PendingGuards` strategies populated). The foreach-shape pre-pass and `ValidateForeachBodyRouting` are NOT orchestrator-owned — they live in `ForeachStrategy.ValidateDefinition`. The `PendingUnmatchedOutcomeGuard` record and `UnmatchedOutcomeGuardStep` are unchanged.

## The orchestrator flow (preserved exactly)

`Load` keeps its current sequence to the letter; only WHERE the per-shape work lives changes. The orchestrator is now a fixed loop with no shape names in it:

```mermaid
flowchart TD
    A["Parse JSON -> SwitchyardDefinition"] --> B["Validate id / steps non-empty"]
    B --> C["Resolve inputLanguage binder (once, fail-fast)"]
    C --> D["Flatten: for each top step, add it + strategyFor(step).ChildSteps(step)"]
    D --> E["Build IdsByStringId (empty-id / duplicate-id fail-fast)"]
    E --> F["Build LoadContext"]
    F --> G["Generic: for each strategy -> strategy.ValidateDefinition(ctx)"]
    G --> H["Per top step: strategyFor(step).Build(step, ctx)"]
    H --> I["Finalize: AppendUnmatchedOutcomeGuards"]
    I --> J["Return WorkflowDefinition"]
```

Behavior is preserved exactly because the shape-specific hooks reproduce today's order: `ForeachStrategy.ValidateDefinition` (step G) runs the foreach-shape pre-pass for every foreach THEN body-routing — the same two operations in the same order `Load` runs today before its build loop; `SchemaStepStrategy.ValidateDefinition` is empty, so leaf/branch validation still happens inside `Build` (step H), after the definition-validation pass, exactly as today. The preserved redundancy also survives: `ForeachStrategy` validates the foreach shape in `ValidateDefinition` (G) AND again inside its own `Build` (H) — identical to today's `ValidateForeachShape` being called both up front and inside `BuildForeachStep`; it is pure validation, and the up-front call exists only to establish diagnostic precedence over body-routing, which is preserved.

## Behavior preservation & testing

- **`Load` signature and the public constructor are unchanged.** Strategies are internal, loader-built.
- **The 93 existing tests pass UNCHANGED.** A test that needs *editing* is the alarm that the refactor altered behavior — stop and investigate, never "fix" the test.
- **Extract incrementally, running `dotnet test Switchyard.sln` after each move:** introduce `LoadContext` and the shared helpers first (mechanical extractions), then lift `ForeachStrategy`, then `SchemaStepStrategy`, then slim `Load` to the orchestrator loop. A regression localizes to the last move instead of hiding in a big-bang rewrite.
- **Diagnostic messages and validation ordering are preserved verbatim** — the messages are asserted by tests, and the ordering decides which message wins.
- Per-strategy unit tests are a nice-to-have, not required; the behavior tests already cover the paths.

## File layout

```
Loading/
  SwitchyardDefinitionLoader.cs   — slim orchestrator; owns the strategy list; keeps only the
                                    shape-INDEPENDENT machinery: binder resolution, id-uniqueness
                                    checks, the generic flatten/validate-definition/build loops,
                                    and the guard finalize. (Body-routing + foreach-shape validation
                                    live in ForeachStrategy.ValidateDefinition, not here.)
  LoadContext.cs
  Shapes/
    IStepShapeStrategy.cs
    SchemaStepStrategy.cs          — leaf + branch (today's BuildStep / BuildBranchOutcomes / ValidateEnumExhaustiveness / ValidateRoutingShape)
    ForeachStrategy.cs             — today's BuildForeachStep / ValidateForeachShape
  StepInputs.cs                    — AddConstantInput / AddConstantObjectInput
  OnErrorApplier.cs                — ApplyOnError / ParseOnExhausted
  StepValidation.cs                — ValidateStepConstructible / ValidateOutputPathSyntax
  (SwitchyardDefinition.cs, UnmatchedOutcomeGuardStep.cs — untouched)
```

Names are refinable during implementation; the decomposition is the point.

## Out of scope

- Any behavior change, message change, or validation-reordering (this is a pure refactor).
- Splitting leaf and branch into separate strategies (they share a code path; separating changes diagnostics).
- Consumer-facing DI changes or consumer-pluggable strategies (YAGNI).
- The actual `while`/`parallel`/`if`/`delay`/`schedule`/`recur` ports — this refactor makes them cheaper to add; it does not add them.

## References

- The class under refactor: `src/Switchyard.Workflows/Loading/SwitchyardDefinitionLoader.cs`.
- ADR-0004 (custom loader over DSL), ADR-0007 (native outcomes routing), ADR-0008/0009 (error handling / silent-failure traps the loader guards).
