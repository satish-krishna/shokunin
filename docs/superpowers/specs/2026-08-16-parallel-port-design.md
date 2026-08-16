# `parallel` Loader Port — Design

**Status:** Approved design, pre-implementation
**Date:** 2026-08-16
**Branch:** `feat/while-if-ports` (this port lands on the same branch as `if`/`while`; PR #6 grows from "while + if" to "the control structures").

## Purpose

Add `parallel` to the loader as an `IStepShapeStrategy` on the strategy layer — the LAST control-structure port before `WorkflowCore.DSL` can be deleted. Unlike `foreach`/`if`/`while` (single-body containers), `parallel` is a MULTI-BRANCH container: N branches run concurrently and join when all complete. Reuses the stock `WorkflowCore.Primitives.Sequence` primitive — no fork, no DLINQ.

Grounded against version-pinned workflow-core `v3.14.0` (`D:\Repos\workflow-core`): the fluent `.Parallel().Do(b1).Do(b2)...` builds a `WorkflowStep<Sequence>` whose `Children` list holds each branch's first step id (`ParallelStepBuilder.Do` → `Step.Children.Add(...)`), and `Sequence.Run` returns `ExecutionResult.Branch([context.Item], ChildrenActive=true)`, then `Next()` when `IsBranchComplete`.

**Verified fan-out mechanism** (`Services/ExecutionResultProcessor.cs:93-97`): on a `Branch` result the executor spawns a child pointer for `each branchValue × each childDefId in step.Children`. So the SAME `Branch` mechanism drives both shapes, differing only in where the multiplicity lives: `foreach` is N items × 1 child (per-item fan-out); `parallel` (`Sequence`) is 1 item × N children (per-BRANCH fan-out). A `Sequence` with N `Children` genuinely spawns N concurrent branch pointers — no custom plumbing, and no spike needed.

## Scope decisions (settled during brainstorming)

1. **Multi-branch shape.** A `parallel` has `branches` — a list of branch-bodies, each a list of leaf steps — not a single `do`. It builds a `WorkflowStep<Sequence>` with one `Children` entry per branch (that branch's first step).
2. **Side-effect-only branches.** Branches run CONCURRENTLY over the shared `Data` JObject. Concurrent WRITES would race (the join-into-JObject race the foreach `RunParallel` finding flagged, still unsolved). So branch steps bind from `Data` (read-only) and are `OutputMode=Discarded` — no write-back. Concurrent reads of an unmutated JObject are safe, so this is race-free, and it reuses foreach's `Discarded` machinery (with `BindsFromItem=false` — bind the document, not an item). A branch cannot return a result into `Data` in v1.
3. **Leaf-only branch steps** (no nested `foreach`/`if`/`while`/`parallel` inside a branch), matching the other v1 container bodies — keeps the single-level `ChildSteps` flatten intact.
4. **No predicate** (unlike `if`/`while`) — `parallel` just fans out; it does not use `PredicateCondition`.

## JSON schema

```json
{
  "id": "fanout",
  "stepType": "parallel",
  "branches": [
    [ { "id": "emailCustomer", "stepType": "SendEmailStep", "inputPath": "$.customer" } ],
    [ { "id": "notifyOps",     "stepType": "SlackStep",     "inputPath": "$.order", "next": "auditOps" },
      { "id": "auditOps",      "stepType": "AuditStep",     "inputPath": "$.order" } ]
  ],
  "next": "done"
}
```

- `stepType` — enforced marker `"parallel"` (any other value rejected).
- `branches` — a non-empty list of branches; each branch is a non-empty list of leaf step definitions. A branch's steps chain among themselves via `next` (like a foreach body); the branch's terminal step has no `next`.
- `next` — the post-`parallel` continuation (runs after ALL branches complete). Optional.
- New POCO field: `[JsonProperty("branches")] public List<List<StepDefinition>>? Branches { get; set; }`.

## The strategy

`ParallelStrategy` is a container strategy alongside `Foreach`/`If`/`While`, inserted into `_strategies` BEFORE the `SchemaStepStrategy` fallback.

- **`Handles`** → `step.Branches is not null`.
- **`ChildSteps`** → `step.Branches?.SelectMany(b => b) ?? Enumerable.Empty<StepDefinition>()` — ALL branch steps, flat, single-level (so the loader's flatten assigns them contiguous ids).
- **`ValidateDefinition`** → the `"parallel"` marker; non-empty `branches`; each branch non-empty; leaf-only branch steps (reject a branch step declaring `Foreach`/`If`/`While`/`Branches`, `outcomes`/`outcomeFrom`, or `outputPath` — branches are side-effect-only). No routing here (the loader runs `ContainerBodyRouting` once).
- **`Build`** →
  - `WorkflowStep<Sequence>` (id = the container's id), `ErrorBehavior` left at default (no predicate to fail; a branch step's own errors follow its own policy).
  - `Children` = for each branch, `idsByStringId[branch[0].Id]` — one entry per branch (the stock fan-out).
  - Null-matching post-parallel `ValueOutcome → next` (same leaf-continuation shape as foreach), if `next` is set.
  - Branch steps: each built via `SchemaStepBuilder.BuildStep(...)` then `StepInputs.AddConstantObjectInput(step, type, nameof(SchemaStep.OutputMode), SchemaStepOutputMode.Discarded)` — side-effect-only, bind-from-Data (NO `BindsFromItem`). All branch steps appended to `ctx.Definition.Steps`.

## `ContainerBodyRouting` — multi-branch extension

`ContainerBodyRouting.Validate` (Task-1 of the while/if work) currently treats each container's single `Do` as one routing scope. `parallel` contributes N scopes — one per branch. The extension:

- A container yields one-or-more BODY SCOPES: `foreach`/`if`/`while` yield one (their `Do`); `parallel` yields N (its `Branches`). `siblingsByBodyId` maps each body/branch step to the id-set of ITS OWN scope (its own branch for a parallel step). `allBodyIds` is every body/branch step across all containers.
- The checks are unchanged in spirit: a body/branch step's `next`/`compensateWith` must stay within its own scope; no outside step's `next`/`outcomes`/`default`/`compensateWith` may target any body/branch step id.
- **Behavior-preservation:** the single-`do` path (foreach/if/while) and its EXACT diagnostic strings are untouched — `kind == "foreach"/"if"/"while"` still reproduces today's messages byte-for-byte (gated by the existing routing tests). `parallel` gets its own phrasing (a branch step's scope is its "branch", not a "do list").

This is the one place a careless change breaks the existing foreach/if/while routing diagnostics — the existing routing tests are the gate.

## Testing

Through `Load(json)` + in-memory host (reusing the established per-file test harness pattern):

- **Fan-out:** a two-branch `parallel` runs every branch's steps (a thread-safe sink records each, like the foreach-parallel test), the `parallel` joins, and continues to `next`. Assert all branch side-effects fired and the workflow reaches `Complete`.
- **Side-effect-only:** `Data` is NOT mutated by branch steps (they are `Discarded`) — assert the document is unchanged except by top-level steps.
- **Multi-step branch:** a branch with two chained steps (`next` within the branch) runs both, in order.
- **Validation rejections:** wrong `stepType`; empty `branches`; an empty branch; a branch step with a nested container / `outcomes` / `outputPath`; and routing that crosses a branch boundary (branch→outside, branch→other-branch, outside→branch).
- **Regression:** the existing 114 tests stay green — additive strategy; the `ContainerBodyRouting` extension must preserve foreach/if/while diagnostics exactly (zero edits to existing routing tests).

## Out of scope (v1)

- Concurrent per-branch write-back into `Data` (the join-into-JObject race — deferred alongside the timer primitives).
- Nested containers inside a branch (leaf-only branches).
- The `delay`/`schedule`/`recur` timer primitives (a separate later session) and the actual `WorkflowCore.DSL` deletion.

## References

- Strategy layer: `IStepShapeStrategy`, `LoadContext`, `ForeachStrategy` (the container template), `SchemaStepBuilder`, `StepInputs`, `SchemaStepOutputMode`, `ContainerBodyRouting`.
- Version-pinned workflow-core source: `D:\Repos\workflow-core` @ `v3.14.0` — `Primitives/Sequence.cs`, `Services/FluentBuilders/ParallelStepBuilder.cs`.
- The strategy contract caveats (list-order precedence; single-level `ChildSteps` flatten) apply. The `if`/`while` ports (same branch) are the immediate precedent for a container strategy.
