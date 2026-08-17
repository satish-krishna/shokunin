# 12. Port the timer primitives (delay / recur / schedule) onto stock workflow-core primitives

Status: accepted

## Context

ADR-0011 ported `foreach`/`if`/`while`/`parallel` and left the timer primitives — `delay`, `recur`, `schedule` — as the last constructs standing between the loader and deleting `WorkflowCore.DSL` (ADR-0004). Timers reuse the ADR-0011 substrate but add two things it did not exercise: a **durable-timer path** (the instance parks in the store and a background worker wakes it after an interval), and, for `schedule`, **fire-and-forget concurrency**. An interval is also a new kind of bound input — a `TimeSpan`, not a predicate or a collection.

A spike (branch `spike/timer-primitives`, verdict GREEN) confirmed stock `WorkflowCore.Primitives.Delay`/`Recur`/`Schedule` park and resume through the public API — including across a Mongo host stop/restart for the durable path — and that `Recur.StopCondition` binds through the same JMESPath-to-bool delegate `while` uses. It also found the wall that shapes `schedule` below: the stock `Schedule` chained as a container *blocks*.

## Decision

Each timer is one `IStepShapeStrategy` (ADR-0010) over an unmodified stock primitive — `WorkflowStep<Delay>`/`<Recur>`/`<Schedule>` — wired through public model types only. No custom primitives, no fork (ADR-0002).

**Interval binding** (`IntervalBinding`): one JSON field, disambiguated by `TimeSpan.TryParse`. A parseable literal is wired as a constant and range-checked non-negative *at load*; anything else is a binder path (the workflow's `inputLanguage`, ADR-0005) resolved at runtime to a `TimeSpan`. A path resolving to null / non-duration / **negative** makes the delegate throw, and the timer carries `ErrorBehavior = Terminate`, so the instance ends `Terminated` — never the uncapped-retry trap (ADR-0009). The negative guard is explicit because `TimeSpan.TryParse("-00:05:00")` *succeeds*; "parses to a TimeSpan" is not sufficient.

**`delay`** — a leaf pause: `Delay.Period` bound, no body, a null-matching `ValueOutcome` to `next` (the ADR-0011 leaf-continuation shape).

**`recur`** — `Recur.Interval` bound, plus a `StopCondition` wired as a JMESPath-to-bool delegate (the ADR-0011 predicate model: terminate on non-bool). `until` MUST resolve to a JSON boolean on the *first* evaluation, before the body runs once, or `ToBool` throws — an author contract. The body is side-effect-only (`OutputMode = Discarded`, binds `Data`); loop progress is the body's own in-`Run` `Data` mutation (iterations are sequential, so no race). Unbounded if `until` never flips — the author's responsibility, as with `while`.

**`schedule`** is the one genuinely new shape. Chained as a container, stock `Schedule` **blocks**: its downstream `next` fires only after the interval elapses *and* the deferred branch completes (`ExecutionResult` waits on `IsBranchComplete`) — which is just `delay`-with-a-body, not fire-and-forget. To get true detachment, `schedule` is wired as a **sibling fan-out**: the schedule step forks, with `next` and the `WorkflowStep<Schedule>` (wrapping the `do` block) as two sibling `Children` of a `Sequence`, so the main flow proceeds concurrently and never waits on the interval. Its body is side-effect-only and binds `Data`, and — because it runs concurrently with the main flow — its effects should be external, not in-`Data` writes (the shared-`JObject` race of ADR-0011).

```mermaid
flowchart LR
    P["preceding step"] --> F["schedule fork (Sequence, 2 Children)"]
    F -->|"Child 0 (real id): next"| M["main flow continues immediately"]
    F -->|"Child 1 (synthetic id): WorkflowStep&lt;Schedule&gt;"| S["Schedule: park interval"]
    S -->|"after interval, detached"| B["do block (side-effect-only)"]
```

**`schedule` is the only shape that emits two physical `WorkflowStep`s per JSON step** (the fork plus the deferred `Schedule`), so it needs a synthetic step id. `LoadContext.NextSyntheticId` seeds *above* the real-id space (`idsByStringId.Count`); each `schedule` mints exactly one; the unmatched-outcome guard steps mint from `Steps.Count` read *after* the whole build loop. The three id ranges — real `{0..F-1}`, synthetic `{F..F+S-1}`, guards from `Steps.Count` — are contiguous and disjoint, so the scheme is collision-proof under multiple schedules and mixed containers. The load-bearing invariant a future synthetic-id consumer must honor: **one synthetic mint ⇒ exactly one extra step in `Definition.Steps`**; mint without adding a step and synthetic ids reach into guard space.

A step declaring **more than one shape marker** — `foreach`/`if`/`while`/`branches`/`delay`/`schedule`/`recur` — fails fast at `Load()` (`ShapeMarkerValidation`), top-level and inside container bodies. Otherwise the first strategy whose `Handles` matches silently wins and the rest are dropped: the silent-no-op class this codebase rejects. The per-strategy body-marker checks do not uniformly cover `delay`/`branches`, so this pass — not those checks — is what closes the multi-marker gap in bodies.

## Consequences

With the timers landed, `WorkflowCore.DSL` is deleted (ADR-0004 fulfilled): the package, the coexistence test, and the transitive `System.Linq.Dynamic.Core` (**CVE-2024-51417**, HIGH) are removed; `SelectNextStep` is confirmed unused. The main library never depended on the DSL, so nothing shipping is lost.

The durable-timer path is proven on Mongo across a genuine process restart — the obligation ADR-0011 named, now discharged. `schedule`'s fan-out forced a latent Mongo persistence bug into the open (multi-`Children` steps did not round-trip through the driver's `ObjectSerializer`), fixed separately in **ADR-0013**. `schedule` carries the arc's only novel correctness risk — synthetic id allocation, riding the id-space internals ADR-0007/0009 warn about — contained by the contiguous-disjoint-ranges argument above.

## Enforced by

Behavioral tests through `Load(json)`, asserting observable behavior (persisted `Data`, `WorkflowStatus`), never internal counters — a parked timer's `Status` is `Runnable` (there is no `Sleeping` status), so "parked" is read from `Data`. Durability uses genuine two-host restarts on Mongo: `delay` parks (`Runnable`, post-marker absent) → host killed → a fresh host resumes to `Complete` with `elapsed >= interval` (an early re-fire on pickup fails the assertion); `recur` killed mid-loop resumes and still stops on `until` (exact count); `schedule`'s detached block fires post-interval across restart while the main flow has already completed. Interval-throw → `Terminated` is proven with a bad-path `delay`. Multi-marker rejection is tested at top level and inside a container body. Each port ran per-task spec+quality reviews and an Opus whole-branch review — non-optional, because it caught the task-seam defects per-task reviews cannot (the parallel-on-Mongo persistence gap of ADR-0013; a false rationale comment on `ShapeMarkerValidation`).
