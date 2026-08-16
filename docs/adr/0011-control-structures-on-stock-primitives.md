# 11. Port control structures onto stock workflow-core primitives

Status: accepted

## Context

Deleting `WorkflowCore.DSL` (ADR-0004) requires reimplementing its control structures — `foreach`, `if`, `while`, `parallel`, and the timer primitives — on our `JObject`/path-binding model (ADR-0003, ADR-0005). The DSL compiles condition and collection *strings* via Dynamic LINQ against a typed POCO; our data is a `JObject`, so DLINQ does not apply. The open question was whether the stock primitives could be driven from our binder through the public API, or whether each construct needed a custom primitive riding the executor internals ADR-0007/0009 warn about.

A spike (PR #3, branch `spike/foreach-primitive`, verdict GREEN) answered it: stock `WorkflowCore.Primitives.Foreach` iterates a JMESPath-selected `JObject` array through a `MemberMapParameter` whose source lambda calls `IPathBinder.Select` — the same binder mechanism `outcomeFrom` uses. The DLINQ mismatch is with the DSL's expression *compiler*, not with the primitives.

## Decision

Each control structure is one `IStepShapeStrategy` (ADR-0010) that builds a `WorkflowStep<TPrimitive>` over an unmodified stock primitive — `Foreach`, `If`, `While`, `Sequence` — wired through public model types only. No custom primitives, no DLINQ, no fork (ADR-0002). Their condition/collection `Inputs` are delegates that evaluate a path expression over `Data`. A custom primitive is the fallback for one specific construct only if a spike finds a wall — and even then it is a `StepBody`, not a fork.

Common shape: a `WorkflowStep<TPrimitive>` whose `Children` name each body's first step id, plus a null-matching post-container `ValueOutcome` routing to `next` (the existing leaf-continuation shape). Body/branch step ids flatten contiguously into the one id space after the container.

**Fan-out is the same `ExecutionResult.Branch` mechanism, differing only in where multiplicity lives** (verified against `v3.14.0`, `ExecutionResultProcessor` spawns a pointer per branchValue × child): `foreach` is N items × 1 child (per-item), `parallel` is 1 item × N children (a `Sequence` with N `Children`, one per branch). No custom fan-out plumbing.

Both shapes reach N concurrent pointers through the identical `|branchValues| × |Children|` product — the multiplicity just sits on opposite factors:

```mermaid
flowchart TB
    subgraph FE["foreach — N items x 1 child"]
        FC["Foreach container"] -->|"Branch: values = the N items"| FV["branchValues = [i0 .. iN-1]  (N)"]
        FV -->|"x Children = [body first step]  (1)"| FP["N pointers: one per item -> the single body"]
    end
    subgraph PA["parallel — 1 item x N children"]
        PC["Sequence container"] -->|"Branch: values = [single item]"| PV["branchValues = [item]  (1)"]
        PV -->|"x Children = [branch0 .. branchN-1 first steps]  (N)"| PP["N pointers: the one value -> each branch"]
    end
```

**Body contracts differ by shape, and the difference is deliberate, not incidental** — driven by what shares the one `Data` JObject:

- `SchemaStep` carries two orthogonal knobs: `BindsFromItem` (read input from `ctx.Item` vs `Data`) and an `OutputMode` enum (`Document`/`Discarded`, reserved `Collected`). Kept SEPARATE so per-item write-back is a purely additive future sink (`Collected`), never a reversal of a v1 coupling.
- **`foreach` bodies** are item-mode and side-effect-only (`BindsFromItem = true`, `OutputMode = Discarded`). Under `runParallel`, only `ctx.Item` is per-iteration-isolated; a body writing to `Data` would hit the shared-JObject race. So the item reaches the body via `ctx.Item` and output is discarded. `$` means "this item" inside a loop body.
- **`if`/`while` bodies** are plain `Data`-binding, `Data`-writing `SchemaStep`s — simpler than foreach bodies. A `while` body MUST write `Data`, or the re-evaluated predicate never changes and the loop never terminates (a consequence, not a choice).
- **`parallel` branches** are side-effect-only reads of `Data` (`OutputMode = Discarded`, no `BindsFromItem`). Concurrent branches over an unmutated shared JObject are race-free precisely because no branch writes back. Per-branch write-back (the join-into-JObject race) is deferred with the door open.

The foreach body contract is the one worth drawing, because it is the only shape where the input is not `Data` and the write is suppressed — the two knobs working together to keep per-item work race-free under `runParallel`:

```mermaid
flowchart LR
    D["workflow.Data (JObject, shared)"] -->|"foreach expr: $.orders"| C["Foreach primitive (container)"]
    C -->|"ExecutionResult.Branch: one child pointer per item"| P["child pointer: ctx.Item = order[i]"]
    P -->|"BindsFromItem=true: ReadInput binds (JObject)ctx.Item"| S["body SchemaStep: TInput from item"]
    S -->|"Execute: side effects only"| X["external effect (API call, event)"]
    S -.->|"OutputMode=Discarded: WriteOutput is a no-op"| D
```

Read the other shapes as variations on which knobs are set: `if`/`while` bodies flip both off (bind `Data`, write `Data`); `parallel` branches keep the discard but bind `Data` instead of an item (`BindsFromItem=false`).

**The predicate model** (`if`/`while`): the field is wired as the primitive's bool `Condition` via a binder delegate; `While` re-evaluates it each iteration for free because workflow-core re-applies Inputs before every `Run`. A predicate resolving to anything but a JSON boolean makes the delegate throw, and the container carries `ErrorBehavior = Terminate`, so the instance ends `Terminated` (loud, once) — never silent-false, never the uncapped-retry trap (ADR-0009). Verified end-to-end against `v3.14.0`: an Input-assignment throw is caught by the executor and routed through `HandleStepException` to `TerminateHandler`, honoring the step's `ErrorBehavior` with no wrapper step. **Predicate expressiveness depends on `inputLanguage`:** JMESPath computes a boolean inline (`total > \`100\``); JSONPath is a path language and must point at an existing boolean in `Data` — inherent to the languages, and an author-facing footgun to document.

**Body/branch routing is scope-validated** by a shared `ContainerBodyRouting` pass across all four container kinds: a body/branch step's `next`/`compensateWith` must stay within its own scope, and no outside step's `next`/`outcomes`/`default`/`compensateWith` may target a body/branch id — both directions, single-level. `foreach`/`if`/`while` keep byte-identical "loop body" diagnostics; `parallel` gets distinct "branch" phrasing.

Every container also fails fast on `outcomes`/`outcomeFrom` declared on itself ("a container is not a branch point") — declaring them is a silent no-op otherwise, the exact class this codebase rejects.

**v1 scope**, each a documented restriction, not a wall: bodies/branches are leaf-only (no nested containers — the single-level flatten caveat of ADR-0010); `if` is then-only (no `else`); `while` is unbounded (an infinite loop is the author's responsibility); no per-item or per-branch write-back into `Data`.

## Consequences

Control structures reuse workflow-core's own tested primitives and fan-out, so the port is loader work, not step reimplementation, and the riskiest code (spawning/joining execution pointers) is never ours. Deleting the DSL is unblocked once the timer primitives (`delay`/`schedule`/`recur`) land — they reuse this substrate but add a durable-timer path (the instance parks and a background worker wakes it) that needs its own proof on Mongo, since only Mongo and in-memory persistence are verified (ADR-0006) and in-memory timers differ across process restart. The cost is the body-contract asymmetry — three different bodies for four shapes — which is real cognitive load, justified by what each shape can safely do with the shared `Data`.

## Enforced by

Behavioral tests through `Load(json)` on an in-memory host, asserting observable behavior, not internal counters: fan-out asserts every body/branch step's side-effect fired (a chained multi-step branch counts its marks, not just `Complete`); side-effect-only asserts `Data` is unmutated by bodies; the `while` loop-exit test is count-based (a masked timeout fails the count assertion, so it cannot fake-green); terminate-on-non-bool asserts the instance ends `Terminated` specifically; the `ContainerBodyRouting` extension is gated by the pre-existing routing tests staying green with zero edits (byte-identical diagnostics). Each port ran per-task spec+quality reviews and an Opus whole-branch review — the whole-branch review is non-optional, because it catches the task-seam bugs (a null-collection landmine into ADR-0009's uncapped retry; unscoped body routing) that per-task reviews structurally cannot.
