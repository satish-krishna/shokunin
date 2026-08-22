# The real activity spine and the second-domain acceptance test (Plan 4, slices A and B)

Status: draft for review
Date: 2026-08-22
Author: Satish (with Bob)

## Context and the crack this closes

The statechart runtime (ADR-0015 through ADR-0024) is durable, locked, observable, and proven end to end on the `feature` domain. But the proof has a hole that the green suite hides: the activity layer is faked. There is not one production `IActivityLauncher` in the codebase — every implementation, all twenty, is a test double (`Scripted`, `Noop`, `Marker`, `Chaining`, `Blocking`, and the rest). Each one hand-feeds the outcome event from C# instead of running the state's activity as a real workflow. The interface comment says so plainly: "A real launcher (Plan 4) starts the activity's own durable workflow ... Tests use a scripted double that publishes a scripted outcome event instead."

So the reusability thesis has two halves, and only one is proven. The state graph as data — states, guards, transitions, `dataSchema` — is real: `feature.statechart.json` loads, the resolver routes, the dispatcher drives it. The activities as data — each state's activity is its own Shokunin workflow definition, launched for real, its completion published back as the next event — has never touched real code. Building an HTTP intake surface (the visible, satisfying piece of Plan 4) on top of an activity layer that only exists as a tape recorder would be decorating a runtime whose load-bearing claim is still an assumption. This plan builds the missing half first, then puts it on trial.

This is on-plan, not a defect: the design always parked the real launcher in Plan 4, and the durable slices deliberately faked activities to isolate the durability, lock, and observability mechanics. What is newly explicit is that "prove the second domain is data" cannot be done as a data-only task today, because the runtime piece that runs any domain's activities for real does not exist yet.

## The corrected reusability bar (the distinction that governs both slices)

The thesis is "a new domain ships as data, and new code is justified only by a genuinely new kind of activity step, never by the domain itself" (ADR-0015, and the statechart design spec). Two kinds of "new code" must not be collapsed:

- **New domain code is the thesis breaking.** A `bonsai`-specific transition workflow, a `bonsai` branch inside the dispatcher, a store or launcher or handler that knows what a `bonsai` is — any of these means the generic runtime failed to stay generic. The runtime must drive a new domain untouched.
- **A new generic step type is the library filling in, and is expected.** There is exactly one step in the library today — the kata agent-run (`waitFor`, ADR-0014). A second domain will need vocabulary that has not been written yet — an HTTP API call, a record write. Writing that as a reusable primitive is not a leak; it is the design working. The primitive serves this domain and waits in the library for the next one.

The discriminator is one question: is the new code a domain-agnostic primitive any statechart could call, or is it shaped like the domain? An `http-call` step passes — anyone can call an API. A `validate-bonsai-style` step fails — that is domain logic in a step costume. This bar replaces any cruder "zero new C#" reading: the observable invariant is that the runtime assemblies do not change, while the shared step library may grow by generic primitives.

## The two slices

```mermaid
flowchart TB
  subgraph A["Slice A -- the real activity spine (build the missing runtime piece)"]
    L["WorkflowActivityLauncher : IActivityLauncher<br/>first production launcher"]
    BR["generic activity bridge<br/>completion -> read outcome -> Dispatch"]
    FA["feature activities as data<br/>build-wf / test-wf / deploy-wf"]
    SP["spike first: prove completion detection<br/>through workflow-core public API"]
  end
  subgraph B["Slice B -- the second-domain acceptance test (put it on trial)"]
    BD["bonsai domain as data<br/>statechart + dataSchema + activities"]
    NP["one new GENERIC primitive<br/>http-call step (library grows by one)"]
    AT["assertion: runtime assemblies unchanged<br/>git diff on Shokunin.Statecharts empty"]
  end
  A --> B
```

Slice A builds the domain-agnostic launcher and bridge and proves them by running the `feature` domain's activities as real workflows, retiring the scripted launcher from the production path. Slice B adds the `bonsai` domain as data and asserts the runtime is untouched while the step library grows by exactly one reusable primitive. Slice A must land first: a `bonsai` failure only means something once the spine underneath it is proven on `feature`, so that a failure is unambiguously "the abstraction leaked," never "the launcher was half-built."

## Slice A -- the real activity spine

The insertion point already exists, which is what keeps this slice contained. `EnterStateStep` (the side-effecting half of a transition, ADR-0014 split-step) already calls `_launcher.Launch(activityId, entity)` at line 59, and every durable, crash-recovery, and lock guarantee is built around that seam. Slice A does not restructure the runtime; it swaps the fake `IActivityLauncher` for a real one and builds what sits behind it.

### Components

- **`WorkflowActivityLauncher : IActivityLauncher`** — the first production implementation. `Launch(activityId, entity)` starts the activity's own Shokunin workflow via `IWorkflowHost.StartWorkflow(activityId, seed)` and arms a bridge correlated by key, mirroring exactly how `EnterStateStep` already arms the escalation timer-and-bridge pair.
- **The activity input contract** — the seed data an activity workflow receives. At minimum the entity id and the entity's `data` (its facts and references), so an activity can read what it needs and remains an ordinary Shokunin workflow with no statechart-specific shape.
- **The generic activity bridge** — waits for the activity instance to finish, reads its terminal output's `event` and `payload`, and calls `IStatechartDispatcher.Dispatch(new StateEvent(entityId, event, payload))`. One bridge shape for every domain. The activity's terminal output carries its own outcome event name by convention (`{ "event": "build.succeeded", "payload": { ... } }`); the event name is the primary router (the `on` key), and JMESPath guards do sub-routing within an event, consistent with the existing fixture model and ADR-0016/0017.
- **`feature`'s activities as data** — `build-wf`, `test-wf`, and `deploy-wf` authored as real Shokunin workflow definitions. Today these exist only as the string activity names a fake intercepts; here they become real definitions, and `FeatureLifecycleTests` (or a durable variant) is re-pointed to run them for real.

### The one real risk, and the spike that retires it first

The generic bridge is the only unproven mechanism in this plan, and it must be de-risked before the plan is written. "A workflow waits for another workflow instance to finish and reads its terminal `Data`" is not a stock workflow-core primitive we have used. The escalation bridge works because the timer explicitly publishes an event it waits on; an activity finishing publishes nothing by itself. So the bridge needs a domain-agnostic way to learn "activity instance X completed, here is its output." The leading candidate is workflow-core's `ILifeCycleEventHub` completion events — one generic subscriber, no per-activity code — reading the completed instance's `Data`; a fallback is a generic completion-emit the launcher attaches. Both are plausible through the public API; neither is proven.

Slice A therefore opens with a throwaway spike (per ADR-0002's no-fork rule and the repo's failure-injection-first discipline): prove completion detection against real Postgres before a line of the plan is committed. If `ILifeCycleEventHub` delivers completion plus a handle to read `Data`, the bridge is easy and the rest of Slice A is mechanical. If the public API cannot cleanly deliver another instance's terminal data, that is a wall to design the launch-and-write path around — discovered now, cheaply — not a fork to cut and not a fact to learn three tasks deep.

### The launch-to-dispatch lifecycle

```mermaid
sequenceDiagram
  participant ES as EnterStateStep (existing seam)
  participant LA as WorkflowActivityLauncher
  participant AC as Activity workflow (Shokunin, real)
  participant BR as Generic activity bridge
  participant DI as IStatechartDispatcher
  ES->>LA: Launch(activityId, entity)
  LA->>AC: StartWorkflow(activityId, seed{entityId, data})
  LA->>BR: arm bridge (correlationKey)
  AC->>AC: run steps (agent / API / ...)
  AC->>AC: terminal output {event, payload}
  Note over AC,BR: completion detected via public API (spike decides the exact hook)
  BR->>BR: read terminal output {event, payload}
  BR->>DI: Dispatch(StateEvent{entityId, event, payload})
  Note over DI: the outcome is the next event -> a fresh transition
```

Crash safety reuses the ADR-0014 split-step reasoning already in place: `EnterStateStep` launching the activity is its own side-effecting pointer downstream of `ApplyTransitionStep`'s single seq-fenced write, so recovery re-runs only the launch, never the write. The bridge's dispatch of the outcome event is itself an ordinary `Dispatch`, subject to the same seq fence and epoch gate every event obeys, so a crash between activity completion and dispatch recovers without a double transition. Activity side-effect exactly-once remains the activity's own idempotency concern (ADR-0014, ADR-0018), unchanged by this slice.

## Slice B -- the second-domain acceptance test (`bonsai`)

`bonsai` is a lifecycle deliberately unlike `feature`'s build/test/deploy, so it can catch a leak rather than retrace a proven path. A representative shape (exact JSON is the implementation plan's job):

```mermaid
stateDiagram-v2
  [*] --> seedling
  seedling --> growing: potted
  growing --> growing: prune.done (not ready)
  growing --> shaped: prune.done (ready)
  shaped --> displayed: styled
  displayed --> dormant: season.ended
  dormant --> [*]
```

A distinct graph, a guard-branch (ready-for-display versus keep-growing), and a self-loop (the growing and pruning cycle), with activities composed from the step library. Because every kata activity today is an agent-run, `bonsai` is chosen to need a genuinely different kind of activity — a plain HTTP API call — so Slice B exercises the "grow the vocabulary as a generic step" path instead of merely asserting it is allowed. If `bonsai` only ever reused the kata step, the test would be too easy to mean anything.

### The assertion, and why it is honest

The acceptance bar is not "zero new C#." It is: **the runtime assemblies do not change, while the shared step library grows by generic primitives only.** Concretely and observably:

- **`Shokunin.Statecharts` (and the dispatcher, loader, launcher, guard evaluation, store) stay byte-for-byte.** The proof is a clean `git diff` on the runtime assemblies. Any change there is the thesis cracking, and that crack is the finding, not a nuisance to patch.
- **New generic steps are allowed and expected.** `bonsai` may add an `http-call` step; it lands in the shared step library next to the kata step, justified by a new kind of work and named for the work (`http-call`), never for the domain. The discriminator is the one question above: could any statechart call this step? An `http-call` passes; a `validate-bonsai-style` fails.
- **`bonsai` itself is data** — `bonsai.statechart.json`, its `dataSchema`, and its activity `-wf.json` definitions — plus a test that loads them. No `bonsai`-specific type appears under `src/`.

### Kill switches

- If driving `bonsai` forces a change to the runtime — a branch in the transition workflow, a special case in the dispatcher, a `bonsai`-aware store — the machinery is not yet reusable. Stop and fix the abstraction before any real domain is built on it; do not special-case.
- If `bonsai` needs a step that cannot be named without saying "bonsai," that is domain logic in a step costume, and the same signal fires.
- A new generic primitive with a domain-neutral name is not a kill switch. It is the expected cost of a second domain and the library working as designed.

## Testing strategy (both slices, behavior only, real Postgres)

Behavior tests only: assert observable state — the persisted entity row, the store and transition-log contents, the published events — never internal counters. A green suite here has shipped a fake-green before, and the safety-critical claims stay guarded by behavior. Real persistence throughout, on Postgres via `EfEntityStore`, mirroring the durable suite's `PostgresFixture`.

- **Slice A, feature on real activities** — `feature` driven through the real launcher and real bridge across `plan -> build -> test -> deploy -> done`, including the `build.failed` loop, asserting the persisted entity row and transition log, with the scripted launcher gone from that path.
- **Slice A, bridge behavior** — an activity that can finish two ways routes to the correct event; a crash between activity completion and dispatch recovers without a double transition (reusing the ADR-0014 split-step recovery proof).
- **Slice B, bonsai lifecycle** — the full `bonsai` lifecycle end to end as data, on real persistence, including its guard-branch and self-loop, driven only by the JSON definitions and the generic runtime.
- **Slice B, the untouched-runtime proof** — the assertion made observable: the new artifacts are `bonsai`'s JSON plus at most one generic step type; the runtime assemblies are unchanged.
- **Slice B, a reused runtime feature** — one existing runtime feature (a deadline or a park) firing for `bonsai` with no new code, proving the features are not secretly feature-specific.

## What this plan is not (deferred, recorded, not surprises)

- **No HTTP intake surface.** The visible API edge for external events sits behind the same `Dispatch` seam and is the next piece of Plan 4, built on the now-proven spine — not in these two slices.
- **No `Failed` / `TimedOut` wiring.** Those `EntityStatus` values are declared and referenced nowhere; they are terminal-outcome semantics best designed against a real, genuinely-failing activity (which the real activity spine now makes possible), and are deferred to the intake slice rather than guessed here.
- **No roll-up, worklist, or real triggers** — unchanged from the statechart design spec's deferrals.

## ADR follow-up

Written after the build confirms the design held, exactly as ADR-0014 was written after its build. Slice A fills in ADR-0015's activity seam with a concrete launcher-and-bridge design and the outcome-event-in-terminal-output convention; expect a new ADR recording that seam and the completion-detection mechanism the spike settles. Slice B's result — runtime unchanged, library grown by one generic primitive — is the evidence that flips the reusability thesis from asserted to proven, and updates the statechart design spec's item 8 status note accordingly. This spec is scaffolding and is deleted once the work lands; the ADRs outlive the branch.
