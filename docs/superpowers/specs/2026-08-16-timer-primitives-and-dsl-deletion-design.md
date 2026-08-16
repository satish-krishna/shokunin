# Timer primitives (`delay` / `schedule` / `recur`) → delete `WorkflowCore.DSL`

Design spec. Status: awaiting review. Branch: `spike/timer-primitives` (throwaway spike present) → real work lands on a fresh `feat/*` branch.

## Goal

Finish ROADMAP follow-on #1: port the timer control structures onto the JSONPath/JMESPath binding model, then delete the `WorkflowCore.DSL` package. This is the closing move of the DSL-port arc — after it, `Switchyard.Workflows` reaches feature parity with the DSL constructs a real workflow could use, and the DSL (already only a test-project dependency, and carrying a HIGH-severity transitive CVE) is removed.

The branching ports (`foreach`/`if`/`while`/`parallel`) are merged. The two remaining DSL-deletion pre-conditions are: the timer primitives land, and `SelectNextStep` is confirmed unused. `SelectNextStep` has been confirmed unused (zero references outside the ROADMAP's own note). So this arc is: build the three timers with a durable-timer proof, then delete.

## Decisions locked (from brainstorming)

| Decision | Choice | Rationale |
|---|---|---|
| Which primitives | All three: `delay`, `recur`, `schedule` | Full parity before retiring the DSL (ROADMAP plan). |
| Interval expression | Single field, literal-or-binder-path, disambiguated by `TimeSpan.TryParse` | Consistent with the engine's runtime-terminate model for predicates; two-field split was over-engineering. |
| Interval failure mode | Terminate (never retry) on unparseable, absent, or negative interval | A bad durable interval otherwise rides the ADR-0009 uncapped-retry trap. |
| Durable-timer proof | Restart-resume on Mongo (kill host mid-park, fresh host resumes) | The in-process wake never exercises the actual risk: park surviving process death. |
| `schedule` semantics | True fire-and-forget via parallel-style fan-out — NOT the chained-container form | The spike proved the chained form blocks; blocking `schedule` is just `delay`+inline body, not worth a keyword. |
| `schedule` risk containment | Sequenced last, behind its own fan-out proof, with "defer `schedule`" as the written fallback | Fan-out + durable timer + shared-`JObject` is the riskiest wiring in the engine and unproven. |

## The spike that grounds this design

A throwaway spike (`src/Switchyard.Workflows.Tests/SpikeTimerPrimitivesTests.cs`, branch `spike/timer-primitives`) wired the stock primitives programmatically through the public API and proved:

- **`delay` restart-resume — GREEN, verified.** A Mongo-persisted instance parked on a `Delay`, host1 was killed mid-park, a fresh host2 (new DI container, same Mongo) resumed it and completed *after* the full interval (`elapsed >= 4s` asserted — an early re-fire would have failed it). This is the entire durable-timer proof obligation, demonstrated on the substrate.
- **`recur` — GREEN.** Iterated its body and stopped when a JMESPath-over-`JObject` `StopCondition` flipped, wired through the exact `PredicateCondition` path `while` uses.
- **`schedule` — wall found (the spike's value).** Wired as a chained container it *blocks*: the downstream step fired only after the interval elapsed AND the deferred branch completed (`mainContinuedAt ≈ scheduledAt ≈ interval`). True fire-and-forget requires wiring it as a sibling fan-out branch instead (see §5.3).

Exact wired shapes (decompiled `WorkflowCore` 3.14.0), carried into the design:

| Primitive | Base | Key members | Notes |
|---|---|---|---|
| `Delay` | `StepBody` | `TimeSpan Period` | Leaf, no `Children`. First run `Sleep(Period)`, on wake `Next()`. |
| `Recur` | `ContainerStepBody` | `TimeSpan Interval`, `bool StopCondition` | `Inputs` re-evaluated each iteration. Single `Children[0]`. |
| `Schedule` | `ContainerStepBody` | `TimeSpan Interval` | Chained-container downstream waits on `IsBranchComplete` → blocks. |

A carried caveat: a parked timer's `WorkflowInstance.Status` stays `Runnable` (there is no `Sleeping` status). "Parked" is observable only via `Data` content and a future `NextExecution` — tests must assert on those, never on a status enum.

## Architecture

The port follows the merged strategy layer without changing the orchestrator. Each primitive is one `IStepShapeStrategy` inserted before the always-true `SchemaStepStrategy` fallback. The registration list becomes:

```
Foreach → If → While → Parallel → Delay → Recur → Schedule → SchemaStepStrategy(fallback)
```

Timer strategies added to `_strategies` in that order; the orchestrator's flatten/validate/build loops stay byte-unchanged, as the last three ports proved open/closed.

### 5.1 `delay` — leaf pause

JSON:

```jsonc
{ "id": "cooloff", "delay": "00:05:00", "next": "retry" }         // literal interval
{ "id": "cooloff", "delay": "$.policy.retryAfter", "next": "retry" } // binder-path interval
```

`DelayStrategy` builds a `WorkflowStep<Delay>`, wires `Period`, and adds a null-matching `ValueOutcome` for `next` (identical to `IfStrategy`'s post-container continuation). No body. `delay` is a leaf: it may carry `next`, must not carry `outcomes`/`outcomeFrom`/`do`.

### 5.2 `recur` — repeat-until

JSON:

```jsonc
{
  "id": "poll",
  "recur": { "every": "00:01:00", "until": "$.job.done" },
  "do": [ /* leaf, side-effect-only body steps */ ],
  "next": "after-poll"
}
```

`RecurStrategy` builds a `WorkflowStep<Recur>`: `Interval` from `every` (literal-or-path, §6), `StopCondition` from `until` via `PredicateCondition.BuildSource` (always a path — a stop condition is inherently a predicate), `ErrorBehavior=Terminate` on a non-bool `until`. `until` MUST resolve to a JSON boolean on the *first* evaluation, before the body runs once — `PredicateCondition.ToBool` throws on an absent/non-bool token. This is a documented authoring contract, load-time-checkable only to the extent the path is syntactically valid.

`recur` is unbounded if `until` never flips — documented, same as `while`.

### 5.3 `schedule` — fire-and-forget deferred block (the risky one)

Intended semantics: the main flow continues immediately; the `do` block runs detached after the interval.

The chained-container wiring blocks (spike §), so `schedule` is wired as a **fan-out sibling branch**, mirroring `ParallelStrategy`'s `WorkflowStep<Sequence>` (N children run concurrently): the `schedule` step forks into two pointers — the main continuation (`next`) and the deferred `Schedule` block — so `next` proceeds without waiting on the block. The deferred block's body is **side-effect-only** (`OutputMode.Discarded`, bind-from-`Data`, no write-back), the same fence `parallel` uses to sidestep the join-into-`JObject` race, since the block runs concurrently with (and after) the main flow.

```jsonc
{
  "id": "send-reminder",
  "schedule": "24:00:00",
  "do": [ /* leaf, side-effect-only body steps */ ],
  "next": "finish-now"
}
```

**This wiring is UNPROVEN.** The spike proved the chained form (which we discard), not the fan-out form. Whether a sibling-branch `schedule` delivers true detached semantics *and* survives a Mongo restart is the open substrate question. Therefore:

> **`schedule` gate.** The first implementation task in the `schedule` segment is a fan-out proof (programmatic, mirroring the spike): does a sibling-branch `schedule` (a) let the main flow complete without waiting, and (b) fire its deferred block after the interval across a host stop/start? GREEN → build `ScheduleStrategy`. RED → **defer `schedule`**: ship `delay`+`recur`, document `schedule` as consciously-deferred with the finding, and proceed to DSL deletion (a conscious drop is ROADMAP-sanctioned). The arc does not stall on `schedule`.

## 6. Interval binding

One field per interval (`delay`, `schedule`, `recur.every`). At load:

1. `TimeSpan.TryParse(value)` succeeds → **literal**. Validate it is non-negative (a negative literal fails fast at load). Wire as a constant `Func` (the `StepInputs.AddConstantObjectInput` mechanism).
2. `TryParse` fails → treat `value` as a **binder path** in the workflow's `inputLanguage`. Wire a runtime delegate: `binder.Select(data, expr)` → coerce to `TimeSpan`.

At runtime (path case): a new `IntervalBinding.ToTimeSpan(token, workflowId, stepId, expr)` mirrors `PredicateCondition.ToBool` — it **Terminates** (never retries) when the token is absent, not a duration, or parses to a **negative** `TimeSpan`. `TimeSpan.TryParse("-00:05:00")` succeeds, so "parses to a TimeSpan" is insufficient; the negative guard is explicit, and runs at load for literals too.

Disambiguation edge: a path expression that also happens to parse as a `TimeSpan` would be read as a literal. No realistic JSONPath/JMESPath expression parses as a `TimeSpan` (they need the `hh:mm[:ss]` colon shape); this is pathological and accepted.

## 7. Body semantics (`recur`, `schedule`)

Follows the `parallel`/`foreach` body contract, with one subtlety that matters for `recur`:

- Leaf-only: body steps carry no `do`/`if`/`while`/`foreach`/`branches`/`schedule`/`recur` (no nested containers in v1).
- Bind-from-`Data`: a body step reads its typed input slice from the document (`inputPath`), not from a per-item slot (there is no item here).
- No loader-wired write-back: `OutputMode.Discarded` — the loader wires no `outputPath` write-slice. This is what "side-effect-only" means; it does NOT mean the body's own `Run` cannot touch the document. A body step's `Run` may still mutate `context.Workflow.Data` directly, exactly as the spike's `recur` body did to make loop progress.
- Boundary fail-fast: a body step declaring `next`/`outcomes`/`outcomeFrom`/`default`/`compensateWith` that crosses the container boundary (either direction) is a load-time error — the seam bug the `foreach` whole-branch review caught.

The `recur` vs `schedule` difference is real and must be documented for authors:

- **`recur` iterates sequentially** — each iteration sleeps `every`, runs the body, re-checks `until`. Nothing runs concurrently, so a body mutating `Data` directly is safe, and is precisely how `until` eventually flips (the spike's `IncrementCountStep` set `done=true` on the third pass). Without some in-`Run` `Data` mutation, `until` can never change and `recur` is unbounded.
- **`schedule` runs its block concurrently** with the main flow (fire-and-forget, §5.3). A `schedule` body mutating `Data` directly therefore races the main flow's writes — the shared-`JObject` race the `parallel` port fenced against. Authors should keep `schedule`-block side effects external to the document (an outbound call, a queue write), not in-`Data`. The loader cannot prevent an in-`Run` mutation; the contract is documented, not enforced at runtime.

`delay` has no body.

## 8. Validation (load-time)

Per-strategy `ValidateDefinition`, in the pre-pass the orchestrator already runs:

- All three fail-fast on `outcomes`/`outcomeFrom` — "a timer is not a branch point," consistent with the other four containers.
- `delay`: no `do`; `next` optional.
- `recur`: `recur.every` and `recur.until` both required; `do` required non-empty.
- `schedule`: `schedule` interval required; `do` required non-empty; `next` optional.
- Interval literals validated (parseable, non-negative) at load; interval paths validated for syntax only (path-into-schema checking is out of scope, per ROADMAP #3).

## 9. The restart-resume proof (Mongo)

Extends the existing `MongoFixture` + host-lifecycle harness (`LoaderLeafTests` pattern: `BuildHost`, poll persistence, fresh-read). One EphemeralMongo, two host lifetimes.

```mermaid
sequenceDiagram
    participant T as Test
    participant H1 as Host 1
    participant M as Mongo (EphemeralMongo)
    participant H2 as Host 2 (fresh DI)
    T->>H1: Start, StartWorkflow
    H1->>M: run pre-timer step, park on timer (Status=Runnable, NextExecution=t+interval)
    T->>H1: observe parked via Data (not status), then Stop() mid-park
    Note over H1: process death simulated
    T->>H2: Start (same Mongo, same definition)
    H2->>M: pick up parked instance
    H2->>M: honor remaining sleep, fire timer after interval
    T->>M: assert Complete, post-timer marker set, elapsed >= interval
```

Behavioral tests (assert observable `Data`/status, never internal counters — the house rule):

- `delay` restart-resume (already green in the spike; becomes a permanent test).
- `recur` restart-resume: parks between iterations, survives a mid-run host restart, still stops when `until` flips.
- `schedule` restart-resume: **only if the §5.3 gate is GREEN** — deferred block fires after the interval across a restart while the main flow had already completed.
- In-process semantic tests: `recur` iterate-and-stop; `schedule` main-continues-immediately.

The throwaway spike file is deleted once these permanent tests exist (the `foreach` spike became `ProgrammaticForEachTests`; here the spike seeds `ProgrammaticTimerTests` + the loader tests).

## 10. Delete `WorkflowCore.DSL`

The closing move, once timers are green:

1. Confirm `SelectNextStep` still unused (currently: zero references outside the ROADMAP note).
2. Remove the `WorkflowCore.DSL` `PackageReference` from `Switchyard.Workflows.Tests.csproj` — this removes the transitive `System.Linq.Dynamic.Core` and **CVE-2024-51417 (HIGH)**.
3. Delete `DslCompatTests.cs` (the coexistence smoke test — moot once the DSL is gone).
4. Clean the stale `WorkflowCore.DSL` doc-comment mentions (`SwitchyardDefinitionLoader.cs`, `LoaderLeafTests.cs`, `ProgrammaticBranchingTests.cs`).
5. Update `ROADMAP.md` (follow-on #1 done) and the `dsl-port-surface` memory.
6. `dotnet test Switchyard.sln` fully green with the DSL gone = arc complete.

The main library has zero DSL references, so deletion loses no shipping capability — only the parity-proof test.

## 11. Out of scope (YAGNI, reserved additive)

- Write-back from timer bodies (`OutputMode.Collected`) — reserved, additive.
- Nested containers / branching inside timer bodies.
- Custom timer primitives (stock primitives suffice — the spike confirmed).
- Path-into-schema validation of interval paths (ROADMAP #3, engine-wide).

## 12. Execution shape

Subagent-driven, mirroring the merged ports: per-task spec + quality reviews, then a **whole-branch Opus review** — the hard-won lesson is that per-task reviews structurally miss bugs at the task seams, and this port has more seams than most (three strategies, an interval binder, a fan-out shape, restart tests). Sequence: `delay` → `recur` → interval binder → restart tests → `schedule` gate → `schedule` (or defer) → DSL deletion.

## 13. Risks / kill-switch

- **`schedule` fan-out walls** → defer `schedule` (§5.3 fallback). Contained: does not block the rest.
- **`recur` restart-resume flakes** → it shares `Delay`'s proven `Sleep` mechanism; a flake is likely test timing, not substrate. Diagnose per the Mongo serialized-collection guidance.
- **Interval-path terminate not observable** → assert the workflow reaches `Terminated` with the offending value, mirroring `PredicateConditionTests`.
