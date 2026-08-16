# ForEach JSON Loader Port — Design

**Status:** Approved design, pre-implementation
**Date:** 2026-08-15
**Depends on:** the ForEach primitive spike (`docs/spikes/2026-08-15-foreach-primitive.md`, branch `spike/foreach-primitive`, PR #3) — GREEN: the stock `WorkflowCore.Primitives.Foreach` iterates a JMESPath-selected `JObject` array through the public API, wired via a `MemberMapParameter` whose source calls `IPathBinder.Select`. This design turns that proven shape into real loader code.

## Purpose

Teach `SwitchyardDefinitionLoader` to load a JSON `foreach` step into the `WorkflowDefinition` shape the spike proved. This is the first of the control-structure ports (ROADMAP follow-on #1) whose endgame is deleting `WorkflowCore.DSL`. It establishes the container/`Do`-body substrate that `while`, `parallel`, and `if` will reuse.

## Scope decisions (settled during brainstorming)

These four decisions bound v1 and every requirement below assumes them.

1. **Typed body binding.** A `foreach` body step is a normal `SchemaStep` that binds the current item as its typed `TInput` — the standard Switchyard model, not a raw `context.Item` read.
2. **Parallel is supported.** `RunParallel` is available in v1 (opt-in; see the default below), not deferred.
3. **Side-effect-only bodies.** A body step binds the item as input and performs side effects; it does NOT write output back into the shared `Data` document. No per-item result collection / write-back in v1.
4. **Leaf-only bodies.** A `foreach` body is a linear chain of steps (`next` routing among themselves); a body step may not branch (`outcomes`/`outcomeFrom`). This keeps the unmatched-outcome-guard machinery from recursing into bodies.

The load-bearing reason decisions 2 and 3 interlock: under `RunParallel`, all iterations share the one `workflow.Data` JObject; only `context.Item` is per-iteration-isolated. So the item can only travel to a body step via `context.Item`, and a body step writing output to `Data` would hit the shared-`JObject` race the spike surfaced. Parallel therefore forces item-sourced input (decision 1 via `context.Item`) and side-effect-only output (decision 3).

## The JSON schema

A `foreach` step is a third step shape, alongside the existing leaf (`next`) and branch (`outcomes`).

```json
{
  "id": "notifyEachOrder",
  "foreach": "$.orders",
  "runParallel": false,
  "do": [
    { "id": "sendEmail", "stepType": "SendEmailStep", "inputPath": "$.customer", "next": "logIt" },
    { "id": "logIt",     "stepType": "LogStep",       "inputPath": "$.id" }
  ],
  "next": "summarize"
}
```

- `foreach` — the collection expression, evaluated by the workflow's declared `inputLanguage` binder against the parent `Data`. Selects the array to iterate. Required; empty/absent is a load-time error.
- `runParallel` — optional bool, **default `false`**. `false` runs iterations sequentially; `true` fans out. The default is sequential because a parallel default would silently expose the shared-`Data` race to an author who never asked for concurrency.
- `do` — an ordered, non-empty array of body step definitions. Empty `do` is a load-time error.
- `next` — the step to run after the whole loop completes. Optional (a `foreach` may be the last step); wired as the post-loop continuation.

Inside `do`, a body step's `inputPath` binds against **the current item, not the document root**. In the example, `"$.customer"` resolves against each order object. This `$`-means-item shift is the central semantic of a loop body and must be unmistakable in user docs.

Item type: typed binding requires each item to be a JObject (an array of objects). A scalar-item array binds the whole item only (empty `inputPath`); an `inputPath` against a scalar item is a load-time error.

## Runtime binding model — `SchemaStep` item-mode

This is the one change to `SchemaStep`, the engine's core step body. It is additive: a new mode beside the existing one, default off, so all existing behavior and tests are unchanged.

- **New property `bool BindsFromItem` on the `SchemaStep<,>` base, default `false`.** The loader sets it `true` on every body step, via the same `MemberMapParameter` constant-Input mechanism it already uses for `InputPath` and `Binder`.
- **When `true`, `ReadInput` sources from `(JObject)ctx.Item` instead of `ctx.Workflow.Data`.** `Binder.Select` is unchanged — it simply receives the item token as its root, which is what makes `$` mean "this item."
- **When `true`, `WriteOutput` is suppressed entirely** — a side-effect-only body never mutates `Data`. Correspondingly the loader rejects an `outputPath` on any body step at load time, so an author expecting write-back fails fast rather than losing data silently under a race.
- `ctx.Item` is per-pointer (set from the `Foreach` primitive's `ExecutionResult.Branch` items), so item-mode reads and the absence of `Data` writes are both race-free under `RunParallel`.

Data flow for one iteration:

```mermaid
flowchart LR
    D["workflow.Data (JObject, shared)"] -->|"foreach expr: $.orders"| C["Foreach primitive (container)"]
    C -->|"ExecutionResult.Branch: one child pointer per item"| P["child pointer: ctx.Item = order[i]"]
    P -->|"BindsFromItem: ReadInput binds (JObject)ctx.Item"| S["body SchemaStep: TInput from item"]
    S -->|"Execute: side effects only"| X["external effect (API call, event)"]
    S -.->|"WriteOutput suppressed — no write to Data"| D
```

v1 limitations this creates, both accepted:

- A body step sees the item, not the parent document. A loop body that needs a root-document value cannot reach it in v1 (stage it into each item upstream, or wait for a later version).
- A body step is side-effect-only. Per-item results are not collected back; map/transform-with-write-back is explicitly out of v1 scope.

## Loader wiring

Because bodies are leaf-only, this is a contained loader change, not a recursive one.

- **Flatten nested ids into one space.** `WorkflowDefinition.Steps` is flat. The id-assignment pass walks top-level steps and, on a `foreach`, assigns the container id `N`, then its `do` body steps `N+1, N+2, …` contiguously, then continues top-level numbering after the body. This keeps `Children = [N+1]` (workflow-core's own `Do` convention) and lets body-internal `next` resolve through the same string→int map. A `foreach` may be the entry step (id 0).
- **Build the container.** `WorkflowStep<Foreach>` with: `Collection` wired via the spike's `Expression.Call(binder.Select)` delegate reading the array from the parent `Data`; `RunParallel` from the JSON bool (constant Input); `Children = [N+1]`; and a null-matching `ValueOutcome` (`Value = _ => null`) whose `NextStep` is the resolved id of `next` (the post-loop continuation, the existing leaf routing shape). The container is NOT item-mode — it reads the document to get the array.
- **Build body steps.** Each is a normal `SchemaStep`-based `WorkflowStep` built the existing way, plus a `BindsFromItem = true` constant Input, with `outputPath` rejected. Body-internal `next` is wired via the string→int map as the null-matching leaf outcome; the terminal body step has no `next`, so its branch completes and the `Foreach` primitive advances.
- **Guard machinery untouched.** Because no body step can branch, the unmatched-outcome-guard append never recurses into a body; top-level branch steps still receive guards exactly as today.

### Load-time validation (all fail-fast at `Load()`)

- A `foreach` step is its own shape: it carries `foreach` + `do`, and must NOT carry `outcomes`/`outcomeFrom` (extends `ValidateRoutingShape`).
- Reject `outcomes`/`outcomeFrom` on any body step (enforces leaf-only bodies).
- Reject `outputPath` on any body step (enforces side-effect-only bodies).
- Reject an empty or absent `foreach` expression.
- Reject an empty `do`.
- The scalar-item constraint (an `inputPath` against a scalar item) cannot be checked at load time — there is no data yet — so it is a documented runtime constraint, not a load-time rejection.

## Testing strategy

TDD through `SwitchyardDefinitionLoader.Load(json)` — from JSON, not the hand-built definition the spike used. The spike proved the target shape; this proves the loader produces it and that item-mode binding works.

Behavioral tests (reusing the spike's `IItemSink` harness, but driving the definition from `Load(json)`):

- Each body step receives the correct item as its typed `TInput` (item-binding verified — assert the DTO the step saw, not just that it ran).
- Side effects fire once per item; the loop continues to `next` after completion.
- `Data` is not mutated by body steps (side-effect-only verified — the document is unchanged except by top-level steps).
- Sequential (`runParallel:false`) and parallel (`runParallel:true`) variants.

Load-time validation tests (assert the fail-fast, message names the offending step):

- Reject `outputPath` on a body step.
- Reject `outcomes`/`outcomeFrom` on a body step (leaf-only).
- Reject empty `do`.
- Reject a step declaring both `foreach` and `outcomes`.
- Reject an empty/absent `foreach` expression.

Regression: the existing 78 tests stay green, since `BindsFromItem` defaults `false`.

## Out of scope (v1)

- Per-item output collection / map-transform with write-back into a result array.
- Branch steps inside a loop body (leaf-only bodies only).
- A body step reaching the parent document.
- Scalar-item typed binding beyond whole-item bind.
- `while` / `parallel` / `if` ports — they reuse this substrate but are separate work.
- The `Schedule`/`Recur` durable-timer proof (a separate obligation on Mongo).

## References

- Spike findings: `docs/spikes/2026-08-15-foreach-primitive.md`; spike tests: `src/Switchyard.Workflows.Tests/ProgrammaticForEachTests.cs`.
- ADR-0004 (custom loader over DSL), ADR-0005 (path-binding JSONPath/JMESPath, no LINQ), ADR-0003 (JObject as data), ADR-0007 (native outcomes routing).
- `SwitchyardDefinitionLoader` (leaf/branch loading, sequential ids, guard machinery); `SchemaStep` (ReadInput/WriteOutput binding).
