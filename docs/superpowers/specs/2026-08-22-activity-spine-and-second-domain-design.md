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
    L["WorkflowActivityLauncher : IActivityLauncher<br/>first production launcher; stamps launch epoch"]
    SW["periodic sweep (source of truth) + per-host<br/>subscriber (fast path); epoch-armed dispatch"]
    FA["feature activities as data<br/>build-wf / test-wf / deploy-wf"]
    MH["multi-host + sweep-recovery + failure tests<br/>(>=2 pods is the deployment reality)"]
  end
  subgraph B["Slice B -- the second-domain acceptance test (put it on trial)"]
    BD["bonsai domain as data<br/>statechart + dataSchema + activities"]
    NP["one new GENERIC primitive<br/>http-call step (library grows by one)"]
    AT["assertion: runtime assemblies unchanged<br/>git diff on Shokunin.Statecharts empty"]
  end
  A --> B
```

Slice A builds the domain-agnostic launcher plus the completion mechanism — a per-host lifecycle subscriber (fast path) over a periodic persistence sweep (source of truth), with epoch-armed idempotent dispatch through the distributed lock — and proves it by running the `feature` domain's activities as real workflows across multiple hosts, retiring the scripted launcher from the production path. Slice B adds the `bonsai` domain as data and asserts the runtime is untouched while the step library grows by exactly one reusable primitive. Slice A must land first: a `bonsai` failure only means something once the spine underneath it is proven on `feature`, so that a failure is unambiguously "the abstraction leaked," never "the launcher was half-built."

## Slice A -- the real activity spine

The insertion point already exists, which is what keeps this slice contained. `EnterStateStep` (the side-effecting half of a transition, ADR-0014 split-step) already calls `_launcher.Launch(activityId, entity)` at line 59, and every durable, crash-recovery, and lock guarantee is built around that seam. Slice A does not restructure the runtime; it swaps the fake `IActivityLauncher` for a real one and builds what sits behind it.

### Components

- **`WorkflowActivityLauncher : IActivityLauncher`** — the first production implementation. `Launch(activityId, entity)` starts the activity's own Shokunin workflow via `IWorkflowHost.StartWorkflow(activityId, seed)`. It slots into the existing `EnterStateStep` seam (line 59) unchanged, and stamps the entity's current `Seq` — the **launch epoch**, which is exactly the entry epoch `EnterStateStep` already computes for the escalation timer — onto the activity so the outcome can later be armed with it.
- **The activity input contract** — the seed an activity workflow receives: the entity id, the entity's `data` (facts and references), and the launch epoch. The activity stays an ordinary Shokunin workflow with no statechart-specific behavior; it reads what it needs and, on completion, leaves its outcome as terminal output `{ "event": ..., "payload": ... }`. The event name is the primary router (the `on` key); JMESPath guards do sub-routing within an event (ADR-0016/0017).
- **The completion mechanism — a fast path over a source of truth (the load-bearing correction).** Deployment is multi-pod from day one, and workflow-core's lifecycle hub (`SingleNodeEventHub`) is per-pod and in-memory — proven lossy across a crash (spike probe A2). So the hub cannot BE the mechanism; the mechanism is the shared database, with the hub as an accelerator over it:
  - **Source of truth — a periodic persistence sweep.** On an interval, every host queries terminal activity instances (`GetWorkflowInstances(Complete)` and the `Terminated`/`Error` siblings) whose entity has not advanced past the activity's launch epoch, and dispatches their outcome. The database is the only thing all pods share, so the sweep is the one path that works across pods and across crashes. Periodic, not startup-only: a healthy cluster that never restarts must still reconcile a completion the fast path dropped.
  - **Fast path — a per-host lifecycle subscriber.** Each host subscribes to `ILifeCycleEventHub`; on `WorkflowCompleted` for an activity it reads the instance (polling until `Status == Complete` — the notification fires *before* the terminal commit, spike §2) and dispatches at once, so the common case does not wait a sweep interval. `WorkflowTerminated`/`WorkflowError` dispatch the failure outcome. The hub is best-effort acceleration, never the guarantee.
- **Epoch-armed outcomes — the idempotency linchpin.** Every outcome, from the subscriber or the sweep, is dispatched **armed with the launch epoch**. `StatechartDispatcher.Dispatch` already runs under the per-entity **distributed** lock (ADR-0025) and epoch-gates armed events, so double-dispatch is idempotent by construction: the first application advances the entity's `seq` past the launch epoch, and every duplicate — a second pod, the sweep racing the live path, a sweep re-running after a crash — is dropped as stale. This reuses the escalation timer's exact mechanism. A *normal* (unarmed) outcome is NOT gated and WOULD double-apply under scale, so arming is mandatory, not optional.
- **The minimal `Failed` path.** A `Terminated`/`Error` activity dispatches an armed failure outcome that marks the entity `EntityStatus.Failed`, so a dead activity is surfaced, never left silently stuck in its state. Full failure-*routing*-as-data (a domain declaring transitions on failure) stays deferred; failure *detection and terminal mark* are in Slice A because their absence is a stall bug (surfaced in review of this design).
- **`feature`'s activities as data** — `build-wf`, `test-wf`, `deploy-wf` authored as real Shokunin workflow definitions emitting deterministic success outcomes. Today they are only string names a fake intercepts; here they run for real, driven by a durable **multi-host** lifecycle test.

### What the spike settled (Task 1, resolved)

The completion-detection spike ran four probes on real Postgres against workflow-core 3.14.0's public API (type names reflection-verified, no fork). The findings that shaped the design above: `ILifeCycleEventHub.Subscribe(Action<LifeCycleEvent>)` delivers `WorkflowCompleted`/`WorkflowTerminated` with a usable instance id but **no `Data` on the event** — the instance is read from `IPersistenceProvider` (A1); the notification **precedes** the terminal-state commit, so a read-then-poll-until-`Complete` is required (§2); the in-memory hub is **lossy across a crash** — a completion with no live subscriber is never re-delivered (A2, RED) — but the completed instance and its terminal `Data` are **fully reconcilable** from persistence on a fresh host via `GetWorkflowInstances(Complete)` (A3, GREEN). That RED/GREEN pair is precisely why the sweep is the source of truth and the hub only the fast path. Probe B confirmed the durable-published-event bridge is also reachable (the fallback), but it does not survive a crash *before* the publish step runs, so it was not chosen.

### The launch-to-dispatch lifecycle

```mermaid
sequenceDiagram
  participant ES as EnterStateStep (existing seam)
  participant LA as WorkflowActivityLauncher
  participant AC as Activity workflow (real, any pod)
  participant HUB as Lifecycle subscriber (per host, fast path)
  participant SW as Periodic sweep (every host, source of truth)
  participant DI as Dispatch (per-entity distributed lock + epoch gate)
  ES->>LA: Launch(activityId, entity)
  LA->>AC: StartWorkflow(activityId, seed{entityId, data, launchEpoch})
  Note over AC: runs on whichever pod picks it up; terminal output {event, payload}
  AC-->>HUB: WorkflowCompleted/Terminated (in-process, best-effort)
  HUB->>HUB: read instance, poll until Complete
  HUB->>DI: Dispatch(outcome, armedSeq = launchEpoch)
  AC-->>SW: if the hub missed it, found by GetWorkflowInstances(Complete)
  SW->>DI: Dispatch(outcome, armedSeq = launchEpoch)
  Note over DI: lock serializes, epoch gate applies the first and drops every duplicate as stale
```

### Crash and concurrency safety

`EnterStateStep` launching the activity remains its own side-effecting pointer downstream of `ApplyTransitionStep`'s single seq-fenced write (ADR-0014), so recovery re-runs only the launch. The new guarantee is idempotency under scale: because every outcome is armed with the launch epoch and every dispatch passes through the per-entity distributed lock and epoch gate, a completion dispatched twice — two pods, the sweep racing the subscriber, or a sweep re-running after a crash — advances the entity exactly once and drops the rest as stale. Leader-elected sweeping is a deferred efficiency optimization (a renewing lease on the same ADR-0025 lock), safe to defer precisely because the sweep is idempotent: redundant sweeps waste a scan, they never corrupt. Activity side-effect exactly-once remains the activity's own idempotency concern (ADR-0014, ADR-0018), unchanged by this slice.

## Slice B -- the second-domain acceptance test (`bonsai`)

`bonsai` is a lifecycle deliberately unlike `feature`'s build/test/deploy, authored entirely as data on the now-merged Slice A spine, so it can catch a leak rather than retrace a proven path. Its concrete shape:

```mermaid
stateDiagram-v2
  [*] --> seedling
  seedling --> growing: planted (human intake -- parks WaitingOnHuman)
  growing --> growing: assess.pending (http: not ready -- self-loop, re-calls)
  growing --> shaped: assess.ready (http: ready)
  shaped --> displayed: styled
  displayed --> [*]
```

The load-bearing state is `growing`. Its activity `assess-wf` is an `http-call` to an assessment API returning `{ "ready": bool }`, and the activity branches on that response -- **as data, through the loader's existing outcome-routing (ADR-0007)** -- to emit either `assess.ready` (-> `shaped`) or `assess.pending` (-> loop back, re-calling). That single state exercises all three things that matter at once: the new `http-call` primitive, the **response->event mapping expressed as JSON** (the actual thesis crux -- if this cannot be authored as data, the crack is found here), and a self-loop that re-launches an activity. `shaped`'s `style-wf` is a deterministic emit activity (reusing Slice A's `EmitOutcomeStep`), and `seedling` parks `WaitingOnHuman` on the `planted` intake event -- the reused runtime feature (HITL/park) proving it is not feature-specific. The `dormant`/deadline from the earlier sketch is dropped: HITL is covered by `seedling`, a deadline is already proven on feature's `deploy`, and adding it stresses nothing new.

### The `http-call` step (the one new generic primitive)

`http-call` is a real, production-quality generic step in a **new opt-in assembly `Shokunin.Workflows.Http`** -- deliberately NOT the core engine, so `Shokunin.Workflows` stays transport-free and the core is provably untouched. It is a `SchemaStep<HttpCallIn, HttpCallOut>` (the `KataLaunchStep` DI-constructed pattern): binds `{ url, method, body?, headers? }`, injects a Flurl client (`IFlurlClientCache`/`IFlurlClient`) -- DI-constructed like every library step, not Flurl's static extensions -- calls, and writes `{ status, body }`. It is domain-neutral: any statechart could call it. Tested with Flurl's `HttpTest`, which intercepts the DI client in an async-scoped context (fine under the serialized suite): canned, stateful responses (`{ready:false}` then `{ready:true}`), no network, no flake. The dependency (Flurl.Http, MIT) lands only in this opt-in assembly.

### The assertion, and why it is honest

The bar is not "zero new C#." It is: **the runtime assemblies do not change, while the step library grows by generic primitives only.** The proof is two permanent, non-brittle facts -- NOT a meta-test that shells out to git:

- **The `bonsai` lifecycle test passes driven purely by JSON** -- `bonsai.statechart.json`, its `dataSchema`, its activity `-wf.json` definitions -- plus the generic `http-call` step. No `bonsai`-shaped type in any `.cs` file. If authoring bonsai forces a line into the runtime, the test cannot pass without it, and that is the finding, surfaced loud.
- **The PR's `git diff --stat` on `engine/src/Shokunin.Statecharts` is empty** (and on the `Shokunin.Workflows` core too -- the only new production code is the `Shokunin.Workflows.Http` assembly). Verified at review, stated as the proof; it lives forever in the commit record. A brittle git-diff-in-a-test is deliberately NOT built -- it reads as a gimmick and breaks on unrelated same-PR edits.

The discriminator for "generic primitive vs domain code" is one question: could any statechart call it? `http-call` passes; a `validate-bonsai-style` would fail.

### Kill switches

- If driving `bonsai` forces a change to the runtime -- a branch in the transition workflow, a special case in the dispatcher, a `bonsai`-aware store, or the loader unable to route `growing`'s response->event mapping as data -- the machinery is not yet reusable. Stop and fix the abstraction; do not special-case.
- If `bonsai` needs a step that cannot be named without saying "bonsai," that is domain logic in a step costume, and the same signal fires.
- A new generic primitive with a domain-neutral name (`http-call`) is not a kill switch. It is the expected cost of a second domain and the library working as designed.

## Testing strategy (both slices, behavior only, real Postgres)

Behavior tests only: assert observable state — the persisted entity row, the store and transition-log contents, the published events — never internal counters. A green suite here has shipped a fake-green before, and the safety-critical claims stay guarded by behavior. Real persistence throughout, on Postgres via `EfEntityStore`, mirroring the durable suite's `PostgresFixture`.

- **Slice A, feature on real activities (single-host baseline)** — `feature` driven through the real launcher, the lifecycle subscriber, and real activity definitions across `plan -> build -> test -> deploy -> done` (the straight-line success path; the `build.failed` retry loop was a scripted-launcher artifact and stays proven by the existing `DispatcherLifecycleTests`), asserting the persisted entity row and transition log, with the scripted launcher gone from that path.
- **Slice A, multi-host (the test that matters, since deployment is >=2 pods)** — two workflow-core hosts on one Postgres: an activity completes on host B and its outcome is applied to the entity exactly once (assert `seq` advances by one, one log hop), proving the epoch-armed dispatch through the distributed lock is safe across pods.
- **Slice A, sweep recovery** — the completing host's fast-path subscriber is suppressed (or its host disposed) before it can dispatch; the other host's periodic sweep finds the terminal activity via `GetWorkflowInstances(Complete)` and reconciles it — the entity still advances, proving the sweep is the real source of truth, not the hub.
- **Slice A, idempotency under double-dispatch** — the same completion presented twice (subscriber and sweep, or two hosts) advances the entity once and drops the duplicate as stale (assert final `seq` and a single log hop), the epoch gate doing its job on armed outcomes.
- **Slice A, failure detection** — an activity that terminates/errors marks its entity `EntityStatus.Failed` via an armed failure outcome and does NOT leave it silently stuck in its state.
- **Slice B, bonsai lifecycle (the acceptance test)** — the full `bonsai` lifecycle `seedling -> growing -> shaped -> displayed` end to end as data on real Postgres, through the merged Slice A spine: `seedling` parks `WaitingOnHuman`, the `planted` event advances it, `growing`'s `http-call` activity runs (Flurl `HttpTest` returns `{ready:false}` then `{ready:true}`), the loader routes the response to `assess.pending` (self-loop, re-call) then `assess.ready`, `shaped`'s emit activity fires, `displayed` completes. Assert the persisted entity row + the ordered transition log (including the `growing -> growing` self-loop hop).
- **Slice B, response->event mapping is data** — the crux, isolated: `growing`'s activity produces different outcome events purely from the `http-call` response via loader outcome-routing, with no `bonsai`-shaped C#. If this cannot be authored as JSON, the acceptance test has found the crack (kill switch).
- **Slice B, the untouched-runtime proof** — `git diff --stat engine/src/Shokunin.Statecharts` (and the `Shokunin.Workflows` core) is empty across the PR; the only new production code is the `Shokunin.Workflows.Http` assembly (the `http-call` primitive); `bonsai` is JSON fixtures only. Verified at review, not by a brittle in-suite git test.
- **Slice B, the `http-call` step in isolation** — a unit test of `http-call` against Flurl `HttpTest`: it binds `{url, method, body}`, issues the call, and writes `{status, body}`; domain-neutral, reusable by any statechart.

## What this plan is not (deferred, recorded, not surprises)

- **No HTTP intake surface.** The visible API edge for external events sits behind the same `Dispatch` seam and is the next piece of Plan 4, built on the now-proven spine — not in these two slices.
- **`Failed` — minimal terminal mark only; `TimedOut` and failure-*routing* deferred.** Slice A wires the minimal `Failed` path (a dead activity marks its entity `Failed`), because its absence is a silent-stall bug. What stays deferred to the intake slice: `TimedOut`, and failure-*routing*-as-data (a domain declaring `on` transitions for a failure event rather than terminating at `Failed`).
- **No roll-up, worklist, or real triggers** — unchanged from the statechart design spec's deferrals.

## ADR follow-up

Written after the build confirms the design held, exactly as ADR-0014 was written after its build. Slice A fills in ADR-0015's activity seam with a concrete launcher + fast-path-subscriber + periodic-sweep design, epoch-armed idempotent dispatch through the ADR-0025 distributed lock, and the outcome-event-in-terminal-output convention; expect a new ADR recording that seam, the multi-pod completion mechanism the spike settled, and the deferred leader-elected-sweep optimization. Slice B's result — runtime unchanged, library grown by one generic primitive — is the evidence that flips the reusability thesis from asserted to proven, and updates the statechart design spec's item 8 status note accordingly. This spec is scaffolding and is deleted once the work lands; the ADRs outlive the branch.
