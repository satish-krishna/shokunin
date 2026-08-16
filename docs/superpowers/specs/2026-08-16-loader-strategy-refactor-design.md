# Loader Strategy Refactor — Design

**Status:** Approved design, pre-implementation
**Date:** 2026-08-16
**Branch:** `refactor/loader-strategies` (off `main` at `9764467`, which includes the merged foreach loader port, PR #4)

## Purpose

`SwitchyardDefinitionLoader` is one 1317-line class of private static methods. It works, but every control-structure port (`while`/`parallel`/`if`/`delay`/`schedule`/`recur` are committed follow-ons) adds another build method and validation, and the class only grows. This refactors it into a strategy-per-step-shape structure so each future port is a new, self-contained unit rather than more surface area on one class — WITHOUT changing any behavior.

This is a **pure behavior-preserving refactor.** The `Load` method signature and the loader's public constructor are unchanged; there is zero consumer impact. The 93 existing tests are the safety net and must pass unchanged.

## Scope decisions (settled during brainstorming)

1. **Strategy per step shape**, with a *minimal* interface. Cross-cutting machinery stays as infrastructure, never forced through the strategy interface.
2. **Two strategies now, not three.** Leaf and branch share a single code path today (`BuildStep`, which internally decides leaf-vs-branch via `ValidateRoutingShape`). Splitting them — or introducing an "exactly one strategy handles this step" ambiguity check — would relocate or reword the existing "declares both outcomes and next" diagnostic and change which error fires first. So the faithful decomposition is `SchemaStepStrategy` (leaf + branch, = today's `BuildStep`/`BuildBranchOutcomes` path) and `ForeachStrategy` (= today's `BuildForeachStep`/`ValidateForeachShape`). Future container shapes (`while`/`parallel`/`if`/…) each get their own strategy alongside `ForeachStrategy`.
3. **Strategies are `internal`, loader-owned — not DI-registered.** The loader builds its strategy list in its constructor from its existing injected fields. No consumer re-wiring; the future shapes are our ports, not consumer-pluggable — consumer-pluggable strategies would be YAGNI.
4. **Validation timing is preserved exactly.** The strategy extraction changes WHERE code lives (which class/file), never WHEN a validation runs. The compensateWith work proved diagnostic precedence is observable behavior, so the current sequence — including the deliberately redundant foreach-shape pre-pass — is preserved verbatim.

## The strategy contract

```csharp
internal interface IStepShapeStrategy
{
    // Shape detection. Dispatch is ordered first-match; SchemaStepStrategy is the always-true fallback.
    bool Handles(StepDefinition step);

    // Per-shape fail-fast validation (e.g. ForeachStrategy validates the foreach shape).
    void ValidateShape(StepDefinition step, LoadContext ctx);

    // Builds one step (SchemaStep leaf/branch) or many (foreach = container + body steps),
    // appending them to ctx.Definition.Steps. Registers any PendingUnmatchedOutcomeGuard into ctx.
    void Build(StepDefinition step, LoadContext ctx);
}
```

- **`SchemaStepStrategy.Handles`** returns true for any non-foreach step (the fallback). Internally it preserves today's `BuildStep` logic exactly: `ValidateRoutingShape` (the leaf-vs-branch decision and the "both outcomes and next" rejection), then leaf null-matching outcome or `BuildBranchOutcomes` (+ `ValidateEnumExhaustiveness`, + pending-guard registration).
- **`ForeachStrategy.Handles`** returns `step.Foreach is not null`. Its `ValidateShape` is today's `ValidateForeachShape`; its `Build` is today's `BuildForeachStep` (stock `WorkflowStep<Foreach>` + item-bound side-effect-only body steps).
- Dispatch: the orchestrator picks the first strategy whose `Handles` is true. Because `ForeachStrategy` precedes `SchemaStepStrategy`, a foreach routes to foreach; everything else to `SchemaStepStrategy`. No new ambiguity mechanism is introduced — the existing mutual-exclusion checks stay exactly where they run today.

**The two traps, handled without bloating the interface:**

- **Guard two-phase:** `Build` only *registers* a `PendingUnmatchedOutcomeGuard` into `ctx.PendingGuards`. The orchestrator runs the finalize-pass (`AppendUnmatchedOutcomeGuards`) after every strategy has built, exactly as `Load` does today. No `Finalize` hook on the interface.
- **Whole-definition validation** (`ValidateForeachBodyRouting`, id-uniqueness, id-flatten) spans all steps and stays orchestrator-owned — it never enters a strategy.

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

Orchestrator-owned (span all steps, stay in the loader): the id-flatten pass, the foreach-shape pre-pass, `ValidateForeachBodyRouting`, and the guard finalize-pass. The `PendingUnmatchedOutcomeGuard` record and `UnmatchedOutcomeGuardStep` are unchanged.

## The orchestrator flow (preserved exactly)

`Load` keeps its current sequence to the letter; only the per-step build/validate bodies move into strategies:

```mermaid
flowchart TD
    A["Parse JSON -> SwitchyardDefinition"] --> B["Validate id / steps non-empty"]
    B --> C["Resolve inputLanguage binder (once, fail-fast)"]
    C --> D["Flatten ids (top-level + foreach bodies) -> IdsByStringId"]
    D --> E["Foreach-shape pre-pass: ForeachStrategy.ValidateShape per foreach (precedence)"]
    E --> F["Whole-def: ValidateForeachBodyRouting(parsed)"]
    F --> G["Build LoadContext"]
    G --> H["Per top-level step: first strategy whose Handles is true -> ValidateShape + Build"]
    H --> I["Finalize: AppendUnmatchedOutcomeGuards"]
    I --> J["Return WorkflowDefinition"]
```

Note the preserved redundancy: `ForeachStrategy.ValidateShape` runs in the pre-pass (E) AND again inside its own `Build` (H) — identical to today's `ValidateForeachShape` being called both up front and inside `BuildForeachStep`. It is pure validation (no side effects); the pre-pass exists only to establish diagnostic precedence over the body-routing check, and that precedence is preserved.

## Behavior preservation & testing

- **`Load` signature and the public constructor are unchanged.** Strategies are internal, loader-built.
- **The 93 existing tests pass UNCHANGED.** A test that needs *editing* is the alarm that the refactor altered behavior — stop and investigate, never "fix" the test.
- **Extract incrementally, running `dotnet test Switchyard.sln` after each move:** introduce `LoadContext` and the shared helpers first (mechanical extractions), then lift `ForeachStrategy`, then `SchemaStepStrategy`, then slim `Load` to the orchestrator loop. A regression localizes to the last move instead of hiding in a big-bang rewrite.
- **Diagnostic messages and validation ordering are preserved verbatim** — the messages are asserted by tests, and the ordering decides which message wins.
- Per-strategy unit tests are a nice-to-have, not required; the behavior tests already cover the paths.

## File layout

```
Loading/
  SwitchyardDefinitionLoader.cs   — slim orchestrator; owns the strategy list; keeps the whole-def
                                    validations, id-flatten, and guard finalize.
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
