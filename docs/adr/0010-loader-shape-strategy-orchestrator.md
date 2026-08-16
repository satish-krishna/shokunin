# 10. Structure the loader as a shape-strategy orchestrator

Status: accepted

## Context

The custom loader (ADR-0004) began as one class of private static methods. Leaf and branch steps were two code paths inside it; `foreach` added a third build method plus its own shape pre-pass and body-routing validation. The committed control-structure ports (`if`, `while`, `parallel`, and later the timer primitives) each threatened another build method and another `if (step.Foreach is not null)` in the flatten and validate passes. The class only grows, and every port edits the same shared orchestration code — the opposite of open/closed, and a standing regression risk for the diagnostics ADR-0007/0009 pin.

## Decision

The loader is a shape-agnostic orchestrator over a list of `IStepShapeStrategy`, one strategy per step shape. The interface has four members: `Handles` (shape detection), `ChildSteps` (nested body step definitions this shape contributes to the flat id space), `ValidateDefinition` (whole-definition validations this shape owns, run once before the build loop), and `Build` (construct the step or steps into `ctx.Definition.Steps`). A per-`Load` `LoadContext` replaces the long parameter lists; stable dependencies are captured by strategies at construction.

The orchestrator holds ZERO shape knowledge. Every place the loader once special-cased a shape — id-flatten, the foreach shape pre-pass, body-routing validation — is a strategy contribution the orchestrator invokes generically over its list. Only genuinely shape-independent machinery stays in the orchestrator: binder resolution, id-uniqueness checks, the flatten/validate/build loops themselves, and the unmatched-outcome-guard finalize pass (strategies only *register* a pending guard into the context; the orchestrator finalizes). This is the line between a strategy pattern that delivers open/closed and one that merely relocates the per-shape `if`-ladder into a dispatch table while leaving the orchestrator shape-aware.

The orchestrator flow carries no shape names — every shape-specific step is a generic call over the strategy list, which is what makes a new port an insertion rather than an edit:

```mermaid
flowchart TD
    A["Parse JSON -> SwitchyardDefinition"] --> B["Validate id / steps non-empty"]
    B --> C["Resolve inputLanguage binder (once, fail-fast)"]
    C --> D["Flatten: for each top step, add it + strategyFor(step).ChildSteps(step)"]
    D --> E["Build IdsByStringId (empty-id / duplicate-id fail-fast)"]
    E --> F["Build LoadContext"]
    F --> G["For each strategy -> strategy.ValidateDefinition(ctx)"]
    G --> H["Per top step -> strategyFor(step).Build(step, ctx)"]
    H --> I["Finalize: AppendUnmatchedOutcomeGuards (from ctx.PendingGuards)"]
    I --> J["Return WorkflowDefinition"]
```

The three shape-specific steps (D, G, H) name no shape; a new port contributes to them through its `ChildSteps`/`ValidateDefinition`/`Build`, and the loop is untouched.

Two deliberate non-decisions, both to preserve observable behavior:

- **Two strategies, not three.** Leaf and branch share one path (`SchemaStepStrategy`, today's `BuildStep`/`BuildBranchOutcomes`); `ForeachStrategy` is the second. Splitting leaf from branch — or adding an "exactly one strategy handles this" ambiguity check — would reword or reorder the existing "declares both outcomes and next" diagnostic. Dispatch is first-match over list order; the always-true `SchemaStepStrategy` is the fallback, kept last.
- **Strategies are `internal`, loader-owned, not DI-registered.** Future shapes are our ports, not consumer-pluggable extension points; consumer-pluggable strategies would be YAGNI.

Two contract caveats bind every future port author (documented on the interface):

- **Dispatch precedence is list order** — a new strategy MUST be inserted BEFORE the always-true `SchemaStepStrategy` fallback, or it never runs. There is no ambiguity assert; it was deliberately omitted to preserve diagnostic precedence.
- **`ChildSteps` flatten is single-level** — the orchestrator does not recurse. v1 containers return their direct body; a genuinely nested container (a container inside another's body) would need its `ChildSteps` to return the fully-flattened descendant set and its `Build` to build all descendants. v1 forbids nesting instead (leaf-only bodies).

## Consequences

Adding a control structure is one new `IStepShapeStrategy` class plus one insertion into the loader's strategy list; the orchestrator's flatten, validate, and build loops never change. That premise held empirically: `if`, `while`, and `parallel` each landed as exactly that (ADR-0011), the three dispatch loops byte-unchanged. The cost is the two caveats above — silent traps if ignored (a strategy after the fallback never runs; a nested container silently loses its descendants) — and that validation *timing* is now spread across strategies rather than linear in one method, so a port that reorders its own `ValidateDefinition` versus `Build` work can still shift which diagnostic fires first.

## Enforced by

The refactor was behavior-preserving: the then-93 tests passed unchanged, and a test that needs *editing* is the alarm that behavior shifted — never "fixed" to go green. Diagnostic messages and validation ordering are asserted by those tests, so a relocated or reworded message surfaces as a red test rather than a silent divergence.
