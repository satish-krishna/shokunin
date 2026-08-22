# Event-driven statechart runtime — the reusable BPM spine (slice 1)

Status: draft for review
Date: 2026-08-20
Author: Satish (with Bob)

## Context and thesis

`Shokunin.Workflows` now has one real workload behind it — the kata orchestration spine (ADR-0014), which proved the engine can durably launch work, park on an external event, and branch on the result. This design is the next workload, and it is a different animal: a long-lived business entity that moves through a lifecycle driven by events, where a single transition may be a trivial bookkeeping flip or a full agent/API orchestration with a human in the loop.

The thesis this slice must prove is not "a feature tracker works." It is that a **reusable, event-driven statechart runtime** works — one where a new domain ships as *data* (a statechart definition plus its activity workflow definitions) and new code is justified only by a genuinely new kind of activity step, never by the domain itself. The feature lifecycle (plan → build → test → deploy) is the *test fixture*. The acceptance test is the second domain: a policy lifecycle (draft → legal-review → published → retired) that ships as new JSON on the same runtime with no new C#. If the feature fixture runs and the policy domain is data-only, the machinery is real. If policy needs an engine or runtime edit, we built a bespoke feature tracker with extra steps and failed.

The settled decisions this spec builds on are recorded permanently as ADR-0015 through ADR-0019; this spec is the slice-1 build plan that stands them up, and it is scaffolding — deleted once the implementation lands, leaving the ADRs behind.

## Model in one paragraph (the load-bearing idea)

Everything is an event, and a state's activity is an event-emitter that lives inside the state (ADR-0015). Entering a state runs its activity (possibly a no-op); the activity emits an event; the machine routes on that event, through a guard, to the next state. A human-gated transition and a fully automated one differ only in *who publishes the event* — a person through the intake edge, or an activity workflow finishing — so there is exactly one execution model, not two. The entity itself is a lean durable row (the source of truth); each event is applied by a short-lived, generic transition workflow that reads the row, evaluates the guard, writes the new state, launches the state's activity, and dies (ADR-0015, ADR-0018).

## Slice 1 scope — the walking skeleton, and what "done" means

Slice 1 is a walking skeleton of the runtime, not the whole platform. In scope:

- **Flat entities only.** No parent-child. Epic → feature roll-up (a parent state that is a function of its children's states) is deferred — it is the sub-problem most likely to tempt computed-state config back into the definition, and it is not needed to prove reusability (ADR-0015).
- **The generic transition workflow**, domain-agnostic, driving the feature fixture end to end.
- **The statechart definition model** (DTOs, loader, JMESPath guards) per ADR-0016 and ADR-0017.
- **The entity store, status projection, and append-only transition log** per ADR-0018.
- **Thin HITL plus a deadline** (ADR-0019): a state parks on an external decision event, optionally raced by an escalation timer. Assignee is plain data; there is no task-management subsystem.
- **The per-entity fenced lock** (ADR-0018) — on the critical path, because a statechart cannot survive concurrent transitions on one entity. **2026-08-21 divergence note:** the durability slice that actually shipped (Plan 2, ADR-0022) relies on the optimistic `seq` fence alone, proven correct against genuine concurrency by `ConcurrentEventsSerializeTests` — a losing writer Terminates cleanly rather than corrupting the row, which is correct but not transparent. The fenced, renewing lock this bullet describes is real but deferred to Plan 3; see the "Per-entity serialization" section below for the full accounting.
- **A minimal intake edge** — external events correlated to an entity and dispatched. Programmatic and a single HTTP endpoint; real webhooks and watchers are later. **2026-08-21 divergence note:** Plan 2 shipped the programmatic seam only — `IStatechartDispatcher.Create`/`Dispatch` (ADR-0022) — with no HTTP endpoint yet; that is Plan 4's job, sitting behind this same `Dispatch` call.
- **The escalation-timer primitive** — the one net-new engine primitive (ADR-0019).

Slice 1 is "done" when the feature fixture runs its full lifecycle against real persistence, HITL-with-deadline is exercised, concurrent events on one entity serialize correctly, and the policy domain runs as data only. It is explicitly *not* done-as-a-platform: no roll-up, no worklist, no group-claim, no real triggers.

## Architecture: three layers, the engine stays ignorant

The engine/service split of ADR-0001 holds, and the principle parallels the kata work exactly: **the engine never learns what a feature is.** It gains one generic capability — the escalation timer — and nothing domain-shaped. The statechart runtime proper is a new *domain-agnostic* layer above the engine; the deployable service supplies the infrastructure (store, intake, lock) and the per-domain activity definitions.

```mermaid
flowchart TB
  subgraph engine["Shokunin.Workflows engine (agent- and domain-agnostic)"]
    EW["EventWaitStep / waitFor<br/>existing (ADR-0014)"]
    TM["timer primitives<br/>delay / recur / schedule (ADR-0012)"]
    ET["escalation timer<br/>NEW: durable delay + epoch-gated emit"]
  end
  subgraph runtime["Statechart runtime (domain-agnostic, NEW)"]
    DEF["definition DTOs + loader<br/>SCXML/XState semantics (ADR-0016)"]
    TW["generic transition workflow<br/>one per event, short-lived"]
    GD["JMESPath guard evaluation<br/>first-match-wins (ADR-0017)"]
  end
  subgraph service["Service (deployable)"]
    IN["intake edge + dispatcher"]
    STORE["entity store + append-only transition log (ADR-0018)"]
    LOCK["per-entity fenced lock (ADR-0018)"]
    ACT["per-domain activity workflow definitions<br/>+ any new step types"]
  end
  DEF --> TW
  TW --> GD
  TW --> ET
  TW -. enters a human/terminal state .-> STORE
  IN --> LOCK
  IN --> TW
  TW --> STORE
  ACT -. HITL activity parks via .-> EW
  ACT -. its completion is the next event .-> IN
```

The transition workflow is **generic and domain-agnostic**: there is one transition-workflow shape for every domain, and all domain behavior comes from the statechart definition *data* it reads. This is the crux of "a new domain is data" — the domain never authors a transition workflow, only its statechart and its activities.

## The statechart definition (ADR-0016)

The authored artifact per domain. SCXML semantics, XState-shaped JSON, our own serialization, validated from DTO-derived JSON schema like every Shokunin definition. The feature fixture:

```json
{
  "entityType": "feature",
  "version": "1.0",
  "dataSchema": {
    "type": "object",
    "properties": {
      "title":     { "type": "string" },
      "riskLevel": { "enum": ["high", "medium", "low"] },
      "prdRef":    { "type": "string" }
    },
    "required": ["title", "riskLevel"]
  },
  "initial": "plan",
  "states": {
    "plan":   { "activity": "plan-wf",
                "on": { "prd.approved": [ { "to": "build" } ] } },
    "build":  { "activity": "build-wf",
                "on": {
                  "build.succeeded": [
                    { "when": "data.riskLevel == 'high'", "to": "test" },
                    { "to": "deploy" }
                  ],
                  "build.failed": [ { "to": "build" } ]
                } },
    "test":   { "activity": "test-wf",
                "on": { "test.passed": [ { "to": "deploy" } ],
                        "test.failed": [ { "to": "build" } ] } },
    "deploy": { "activity": "deploy-wf",
                "deadline": { "after": "PT2H", "emit": "deploy.timed-out" },
                "on": { "deploy.succeeded": [ { "to": "done" } ],
                        "deploy.timed-out": [ { "to": "build" } ] } },
    "done":   { "terminal": true }
  }
}
```

The DTOs are immutable records: `StatechartDefinition` (entityType, version, dataSchema, initial, states), `StateDefinition` (activity?, deadline?, on, terminal), `TransitionDefinition` (when?, to), `DeadlineDefinition` (after, emit). The runtime status enum is deliberately absent from the definition — it is a projection, not authored (ADR-0018).

The `dataSchema` is the domain's shared data contract (ADR-0020): an authored JSON Schema for the entity's `data`, referenced by both guards and activity-step bindings, so a new domain's data shape is *data*, not a per-domain DTO that would break the no-new-code bar. It bites twice. At load, every guard's JMESPath path and every activity step's entity-data binding is validated against it, so a typo (`data.riskLevl`) or drift fails fast at `Load()` rather than surfacing as a silent misroute weeks later. On write, entity `data` is validated against it on the sequenced path (below), open — declared fields type-checked, undeclared fields allowed through — so a malformed activity write is rejected before it persists. The `dataSchema` owns the shared `data` document; a step body's own DTO-derived schema still owns that step's local I/O slice (ADR-0003, ADR-0005); the loader validates the binding between them, so the two schema sources compose rather than drift.

```mermaid
stateDiagram-v2
  [*] --> plan
  plan --> build: prd.approved
  build --> test: build.succeeded (riskLevel=high)
  build --> deploy: build.succeeded (default)
  build --> build: build.failed
  test --> deploy: test.passed
  test --> build: test.failed
  deploy --> done: deploy.succeeded
  deploy --> build: deploy.timed-out
  done --> [*]
```

## The runtime data model (ADR-0018)

`EntityInstance` is a lean row — `id`, `entityType`, `state`, `status` (the `EntityStatus` projection: in-progress, waiting-on-human, failed, timed-out, completed), `data` (a `JObject` of facts and *references*, never activity blobs), `seq` (the concurrency fence), `closedAt?`. `TransitionRecord` is the append-only audit log — `entityId`, `seq`, `from`, `event`, `guard?`, `to`, `by?`, `at`. `StateEvent` is the inbound shape — `entityId`, `type`, `payload?`, `by?`, `id` (a dedupe key). Bulk outputs and full history live in the activity workflows and the log; the entity row stays cheap to load on every event across a months-long life.

## The transition lifecycle (ADR-0015)

One event is one short-lived, generic transition-workflow instance. The activity's *completion* is a fresh event that starts the *next* transition — the transition workflow does not wait for its own activity, it launches and dies, which is what keeps instances bounded.

```mermaid
sequenceDiagram
  participant EX as External / Activity
  participant IN as Intake + dispatcher
  participant LK as Per-entity lock
  participant TW as Transition workflow (generic, short)
  participant ST as Store + log
  participant AC as Activity workflow
  EX->>IN: event {entityId, type, payload}
  IN->>LK: acquire(entityId)
  IN->>TW: start transition (entityId, event)
  TW->>ST: load entity (state S, data, seq)
  TW->>TW: resolve (S, event) -> guards first-match -> target T
  TW->>ST: write {state:T, status}, append log (seq-fenced)
  alt T has an activity
    TW->>AC: launch activity workflow
  else T is human-gated or terminal
    TW->>TW: none to launch (status waiting-on-human / completed)
  end
  opt T has a deadline
    TW->>TW: arm escalation timer (epoch = new seq)
  end
  TW->>LK: release
  TW-->>IN: complete (die)
  AC->>AC: run (agent / API / HITL park via waitFor)
  AC->>IN: PublishEvent(outcome, entityId)
  Note over AC,IN: this outcome is the next event, starting a fresh transition
```

Crash-safety reuses the ADR-0014 split-step trick: the state write plus activity launch is the side-effecting pass and must complete as its own pointer, so recovery never double-applies. The activity's at-least-once launch and its own side-effect idempotency are the activity's concern, not the machine's (ADR-0018).

## Guards (ADR-0017)

`when` is a JMESPath boolean over the entity plus the activity outcome; transitions for an event are ordered, first true wins, an entry without `when` is the default. JMESPath is bounded by construction and already the engine's sanctioned binding language (ADR-0005), so conditional routing is data with zero new grammar. A guard that needs information not already in the document is not a guard — it is an activity step (code) that emits its result as an event.

## HITL and the escalation timer (ADR-0019)

A human-gated state has no automated activity; entering it sets `status = waiting-on-human` and the machine waits for an external decision event through intake. A `deadline` arms the **escalation timer** — the one net-new engine primitive. It composes the durable `delay` (ADR-0012) with an *epoch-gated emit*: when a state with a deadline is entered at `seq = N`, a durable timer is scheduled for `+after`; on fire it reloads the entity and emits the timeout event **only if the entity is still in that state at the same entry epoch** (`seq` unchanged), otherwise it is a no-op. A real event that transitions the entity out increments `seq`, so a late timer no-ops. That epoch check is what makes timeout-races-event produce a single deterministic winner — never a double transition. Assignee, worklist membership, and reassignment are plain data and ordinary events; reassignment changes who without moving state, which is why it is not a transition.

## Per-entity serialization — the tallest pole (ADR-0018)

A statechart cannot survive two events transitioning one entity at once. The dispatcher acquires the **fenced, renewing per-entity lock** before starting a transition workflow, and every write to the entity row goes through the `seq` fence. This is the lock already designed for the service (a spike and a written plan in the planning repo), now a requirement. Fencing buys state safety, renewal buys throughput, and neither buys side-effect exactly-once for the activities a transition launches — that stays the activity's own idempotency concern.

**2026-08-21 divergence note (Plan 2 / ADR-0022):** what actually shipped for the durability slice is the `seq` fence ALONE — `StatechartDispatcher` does not acquire any lock before starting a `TransitionWorkflow` instance. `ConcurrentEventsSerializeTests` proves this is still correct under genuine concurrency (no lost update, no torn row: exactly one of two racing writers commits, the other Terminates on `ConcurrencyException`), but it is acceptable, not transparent, serialization — the losing event is dropped rather than blocked-then-cleanly-reapplied. The fenced, renewing lock this section describes is real and still planned; it is Plan 3's job, layered on top of the fence this slice already proved correct, to turn "correct but the loser drops" into "correct and the loser waits its turn."

**2026-08-21 Plan 3 design note (settled in brainstorming, refines this section and the ADR-0015 sequence diagram above):** the lock lives in the DISPATCHER around a SYNCHRONOUS transition run, not in the transition workflow around an async one. `StatechartDispatcher.Dispatch` acquires the per-entity lock, runs the transition via `ISyncWorkflowRunner.RunWorkflowSync(TransitionWorkflow.Id, …, persistSate: true)`, and releases in a `finally` — the sequence diagram above (transition workflow releases the lock at the end of a fire-and-forget `StartWorkflow`) is superseded by this. This works because the transition workflow does not park — `EnterStateStep` launches the activity and the escalation timer via `StartWorkflow` (enqueue, returns immediately) and completes — so it is shaped for synchronous run-to-completion, and the lock is then trivially held on the dispatcher thread for a sub-second span. `persistSate` stays TRUE: the split-step instance is still persisted per pointer, so ADR-0022's crash-recovery guarantee (`TransitionCrashRecoveryTests`) is preserved unchanged — recovery is simply the background host resuming a sync-persisted instance rather than an abandoned async one; the persisted instance is transient and purgeable-on-completion. This amends ADR-0022's "dispatcher starts one instance per event via `StartWorkflow`" execution surface to "runs it synchronously-under-lock via `RunWorkflowSync`," recorded there as a dated note when Plan 3 lands. One invariant the sync model imposes: activity and timer COMPLETIONS must dispatch off-stack (as real `StartWorkflow`-based launches do), never synchronously within a transition run, or a non-reentrant per-entity lock self-deadlocks on its own key — pinned by a test.

**Substrate and the fencing split (Plan 3):** the lock is a single-instance Redis lock (`SET key token NX PX ttl` to acquire, a Lua `get==token then del` compare-and-delete to release) behind a one-method `IEntityLock` port — testable with a fake, and the reuse hook for the later host lock. Not multi-master Redlock: no independent Redis masters run yet, so Redlock's ceremony buys nothing. Redlock does NOT provide monotonic fencing tokens regardless (Kleppmann) — so correctness never rests on Redis. The `seq` fence stays the Kleppmann fencing token and the correctness backstop; the Redis lock buys only transparency (the loser waits and re-applies onto the winner's new state instead of Terminating) and, by making "concurrent advance" not exist, closes the ADR-0022 (a) double-launch and (c) epoch-gate-TOCTOU windows by construction. Testcontainers Redis backs the tests, mirroring the Testcontainers.PostgreSql fixture the durable suite already uses.

**Renewal is deferred out of Plan 3** (this narrows the "fenced, renewing" above to "fenced" for now): a transition is a short workflow, a 30s lease TTL dwarfs a sub-second run, and a blown TTL is caught by the `seq` fence — so renewal buys nothing here. Renewal is a host-lock concern (long-lived instances) and is added only if a failure-injection test shows a healthy-but-slow transition getting re-picked.

**Two ADR-0022 carry-forwards fold into Plan 3, one moves to Plan 4.** IN: (b) a PROVIDER-SUPPLIED unique-violation classifier injected into the EF base so `EfEntityStore.Create` maps a genuinely-concurrent duplicate `Create` to `ConcurrencyException` for provider parity — the classifier keeps the EF base Npgsql-free per ADR-0021; and (d) cancellation of a state's armed escalation-timer/bridge pair on exit (the entity tracks its armed instance ids; the next transition terminates the old pair before arming the new), turning today's benign orphan-leak into clean teardown. OUT to Plan 4: wiring the `Failed`/`TimedOut` `EntityStatus` values, which is terminal-outcome semantics with no real consumer until Plan 4's real (and genuinely-failing) activities exist — the terminal-kind schema shape designs itself correctly against a real failing activity rather than being guessed against a test double here.

**Discipline (your memory's failure-injection-harness-first rule):** Plan 3's first task is the failure-injection harness plus two RED reproductions on real Postgres + Redis, asserted on observable state, BEFORE any lock code — double-launch (two concurrent events into an activity state → assert the activity launches once → fails today), and non-transparent serialize (two concurrent valid events, the second valid from the first's target → assert the entity ends at `seq=2` with both hops logged → fails today, the loser Terminates at `seq=1`). The lock then turns both GREEN.

**2026-08-21 divergence note (Plan 3 build, ADR-0023): the literal double-launch scenario above turned out to be a GREEN-only regression net, not (a)'s actual RED reproduction.** The scenario as scripted — two concurrent dispatches of the SAME event resolving to the SAME single entry — never reproduces the bug even without the lock: Plan 2's atomic, seq-fenced `SaveWithLog` already stops the same-seq loser inside `ApplyTransitionStep`, before `EnterStateStep` ever runs, lock or no lock (`DoubleLaunchSerializeTests` is this green-only net, kept in the suite for the scenario it names). The REAL (a) proof needed a different shape, found during Plan 3's build: TWO DIFFERENT, both individually valid transitions (no write conflict at all), where the first transition's `EnterStateStep` is delayed long enough for the second, independent transition to complete first — so the delayed `EnterStateStep` re-reads a state a second transition already moved past and launches redundantly against it. `StaleEnterStateReadTests` is this proof: RED without the lock (`host.StartWorkflow` directly), GREEN with it (through `StatechartDispatcher.Dispatch`, which cannot even let the second transition begin until the first's entire synchronous run completes). Recorded here, and in ADR-0022's 2026-08-21 dated update and ADR-0023, so a future reader does not mistake the originally-scripted scenario for the gap the lock actually had to close.

## Components to build

- Engine: the escalation-timer primitive (durable delay + epoch-gated conditional emit).
- Runtime: definition DTOs and loader; the `dataSchema` and its load-time path validation for guards and step bindings, plus validate-on-write of entity `data` (ADR-0020, permissively licensed JSON Schema validator); JMESPath guard evaluation; the generic transition workflow (apply-transition and enter-state, as ADR-0014-style composed steps).
- Service: the entity store and append-only transition log; the intake edge and dispatcher; the per-entity fenced lock; the feature and policy statechart definitions and their activity workflow definitions (the agent activities reuse the kata `waitFor` composition).

## Deliberate gaps and deferrals (recorded, not surprises)

- **No roll-up / hierarchy** — flat entities only; parent states as functions of children are slice 2 (ADR-0015).
- **No task-management subsystem** — no worklist UI, escalation hierarchy, or group-claim/contention; those reuse the same lock if ever built (ADR-0019).
- **Activity side-effect exactly-once is not solved here** — the lock does not buy it; a mutating activity owns its idempotency key, exactly as the kata acting-slice defers (ADR-0014, ADR-0018).
- **Real triggers** — alert webhooks, file-upload watchers, message-queue intake — are later; slice 1 uses programmatic start and one HTTP endpoint.
- **Definition versioning of in-flight entities** — the store-as-truth model makes it *possible* (entities are not pinned to a running instance), but the migration policy (does a live entity adopt v2 mid-life?) is deferred until a real version change forces the choice.

## Testing strategy

Behavior tests only — assert observable state (persisted entity row, store and log contents, published events), never internal counters; a green suite here has shipped fake-green before, and the safety-critical claims are guarded by behavior.

1. **Feature fixture, full lifecycle** — programmatic start through plan → build → test → deploy → done, including the `build.failed` loop, against real Mongo. **2026-08-21 divergence note:** ADR-0021 (persistence provider adapters, decided after this spec was drafted) made the backend a deployment choice rather than a Mongo-only given; Plan 2's durability suite (`DispatcherLifecycleTests` et al.) runs this exact lifecycle against real Postgres via `EfEntityStore`, with the identical behavior proven against Mongo separately by the shared `EntityStoreContractTests`. The fixture and the assertions are as designed; only "real Mongo" narrows to "real Mongo or Postgres, provider-parity proven either way."
2. **Guarded routing** — `build.succeeded` with `riskLevel=high` reaches `test`; with the default reaches `deploy`; the guard is also unit-tested in isolation against fixture `JObject`s.
3. **HITL resume** — a human-gated state parks `waiting-on-human` and resumes on the external decision event, recording the actor in the log.
4. **Escalation race (the one that keeps the deadline honest)** — the timer and the decision event racing produce a single winner: a decision before the deadline transitions and the late timer no-ops; no decision fires the timeout and transitions; asserted against real persistence, mirroring the kata publish-before-subscribe race.
5. **Per-entity serialization** — two events for one entity applied concurrently serialize with no lost update and no torn read.
6. **Lean record and audit** — the entity row stays bounded (references, not blobs) across a many-event run, and the transition log alone reconstructs the full history.
7. **Schema validation (load and write)** — a definition whose guard or step binding names a field absent from the `dataSchema` fails at `Load()`; an activity write that violates a declared field's type is rejected and not persisted, while an additive undeclared field passes through (ADR-0020).
8. **The acceptance test** — the policy domain runs its lifecycle as data only, with no new engine or runtime code, only its statechart, its `dataSchema`, and its activity definitions (and a new step type only if an activity genuinely needs one). **2026-08-21 status note:** not yet built. Plan 2 proved the durability/dispatcher/epoch-gate mechanics on the feature fixture alone; the second-domain acceptance test this item describes remains the actual test of "a new domain is data," still to run.

## Kill switches

- If the generic transition workflow cannot stay domain-agnostic — if the feature fixture forces feature-specific branches into it — the "new domain is data" thesis is broken; stop and reconsider before adding domains, do not special-case.
- If per-entity serialization cannot be made correct through the public lock and `seq` fence against real concurrency, that is a wall (ADR-0002's no-fork rule) — redesign the write path, do not weaken the test.
- If the policy acceptance test needs engine or runtime edits rather than data, slice 1 has not met its bar — the machinery is not yet reusable, and that is the signal to fix the abstraction, not to ship.

## ADR follow-up

The settled decisions are recorded now as **ADR-0015** (statechart runtime over the engine), **ADR-0016** (SCXML/XState semantics, our serialization), **ADR-0017** (JMESPath guards, first-match), **ADR-0018** (lean projection, serialized writes), **ADR-0019** (thin HITL plus escalation timer), and **ADR-0020** (the authored, shared, load-validated entity `dataSchema`) — all **Status: proposed**, because the code is not yet written. Each carries an "Enforcement (planned)" section that flips to a real "Enforced by" gate with test and file references once the implementation confirms the design held, exactly as ADR-0014 was written after its build. This spec and the implementation plan that follows are deleted once the work lands; the ADRs outlive the branch.
