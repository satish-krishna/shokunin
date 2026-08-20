# Kata orchestration — the first real workflow (slice 1)

Status: draft for review
Date: 2026-08-19
Author: Satish (with Bob)

## Prerequisite: the Switchyard to Shokunin rename

The name `Switchyard` collides with an existing Nvidia workflow product, and the engine is now the orchestrator the kata family's README always named and never built (`Shokunin` — "runs many forms"). So the engine is renamed `Switchyard` to `Shokunin` as its own atomic PR before any code in this spec is written, so nothing is born under the dead name. This spec uses the post-rename name `Shokunin` throughout. The rename is mechanical (namespaces, csproj/package ids, ADRs, `NOTES.md`, `ROADMAP.md`, memory files) and carries no behavior change; it is out of scope for this design beyond being step zero.

## Context and thesis

`Shokunin.Workflows` (the engine, formerly Switchyard) is test-proven but not workload-proven — its only consumer today is the test suite, and the binding model (read-slice, typed step, write-slice, branch-on-enum) is an assumption the first real service was always going to stress. This is that first real service: an **agent orchestrator** that runs `kata` runs as workflow steps.

`kata` (the sibling Rust project at `../kata`) is a launcher for a single headless coding-agent run. It takes a run-spec (`task`, `workdir`, `skills`, a `leash` of turns/time/budget), drives `claude -p` to completion, streams a frozen JSON-line event protocol on stdout, and exits with a frozen code (`0` completed, `122` budget, `124` timeout, `125` turn cap, `130` cancelled). One kata is one bounded agent job.

The thesis slice 1 must prove: a JSON-authored Shokunin workflow can launch a **real** kata, read the agent's structured verdict, and branch on it — durably, without blocking a thread for the length of the agent run. If that holds against a real agent, the binding model has met its first real workload.

## Slice 1 is the spine of real service #1, not the whole service

An explicit scoping commitment, measured against the ROADMAP's own bar (the toy "call-an-API-and-write-a-record" workflow validates plumbing but does not count as one of the three real services). Slice 1 stops at *recording* the triage verdict — it reads the road sign, it does not turn the wheel. That is deliberately more than the toy (it binds a real agent's non-deterministic verdict and branches on it — the roadmap's stated unstressed unknown), but it is deliberately less than a finished service (nothing acts on the decision). **Real service #1 is therefore not "done" until a later slice lets a kata verdict act on the world, crash-safely** — the mutating action, gated on the durable run-queue and the failure-injection harness. Slice 1 is the spine; the acting slice is what earns the "real service" badge. This spec plans the spine and books the acting slice as its completion, so the hard 80% (act durably, roughly-once) is never quietly skipped by declaring the easy 20% a victory.

## What the agent decides must come back as data

The load-bearing constraint. kata's frozen contract hands back only an **exit code** and **passthrough prose** (`assistant.text` — explicitly "not a Kata-defined value"). There is no structured-result channel in its event protocol. The exit code says the run *finished*; it says nothing about what the agent *decided*. Branching on the exit code alone is process supervision, not agent orchestration.

So the verdict travels by an **output-artifact convention we own**: an orchestration-grade kata writes a `result.json` into its `workdir`, in a schema Shokunin defines, and the host runner reads that file after the run completes. This needs zero change to kata's frozen surface, it is a file a test can assert against, and it makes the kata-to-workflow contract explicit instead of hoping prose parses. Rejected alternatives: parsing the last `assistant.text` (one reworded sentence misfires the branch — fragile as wet paper); adding a `run.result` event to kata (cleanest long-term, but a two-repo change to a frozen contract — deferred, see below).

## Runner model: park on an event, never block

A kata run is minutes long, expensive, and — for a remediate job — side-effectful. A blocking step body would tie up an execution slot for the whole run and, worse, workflow-core **re-runs an incomplete step on recovery** — a host crash mid-run would re-run the agent, double-spending tokens and repeating side effects.

Instead the step uses workflow-core's **external events** — the same durable park-and-resume shape, but with an *external* wake source (something outside the engine calls `PublishEvent`). Note this is net-new to the codebase: the timer primitives park via workflow-core's *sleep/schedule* (the engine wakes itself); no code here uses the `WaitFor`/`PublishEvent` path yet. The timer work proves an instance can durably park and survive a restart (persistence, the scoped serializer on parked `Data`); it does not prove the event path.

```mermaid
flowchart LR
  subgraph engine["Shokunin.Workflows engine library (agent-agnostic)"]
    SS["SchemaStep machinery<br/>existing"]
    WFS["generic waitFor shape<br/>new IStepShapeStrategy"]
    WFP["stock WaitFor primitive"]
    WFS --> WFP
  end
  subgraph service["Shokunin service subtree (knows about kata)"]
    LB["KataLaunchStep<br/>a SchemaStep"]
    IL["IKataLauncher"]
    RUN["in-process kata runner<br/>IKataLauncher impl"]
    PUB["reads result.json and exit code<br/>calls host PublishEvent"]
    LB --> IL
    IL -. implemented by .-> RUN
    RUN --> PUB
  end
  SS -. hosts .-> LB
  PUB -. kata done event .-> WFP
```

## Architecture: the engine/service split

The split follows ADR-0001, and the design principle is sharp: **the engine never learns what a kata is.** It gains one generic capability — awaiting an external event — and nothing else. Everything kata-specific (the run-spec, `result.json`, the runner, the `IKataLauncher` abstraction) lives in the service. A kata workflow is *composed* from generic engine pieces plus service-provided step bodies, not expressed as a bespoke engine shape. (An earlier draft put a `KataStrategy` in the engine's loader; that was a layering error — domain knowledge in the agent-agnostic engine — and is dropped.)

A kata step is therefore **not one step** but a **two-step composition** authored in JSON: a launch step, then a wait step, then a branch. The split is not incidental — it is what buys crash-safety. The launch has a side effect (spawn kata); the stock `WaitFor` is safe as a single re-entrant body *only because its park pass has no side effect* (`WaitFor.Run` returns `WaitForEvent` when `!EventPublished`, `Next` with `EventData` when published). Fold the launch into that same pass and a crash-while-parked re-runs it with `EventPublished` still false — it cannot tell "first launch" from "recovery", so it re-launches. Keeping them separate means the launch step *completes* (workflow-core never re-runs a completed pointer) and the wait step stays side-effect-free.

### Engine library (`Shokunin.Workflows`) — one generic addition

A new **`WaitForStrategy : IStepShapeStrategy`** for a generic `waitFor` step shape, inserted before the always-true `SchemaStepStrategy` fallback (per the dispatch-order rule in `IStepShapeStrategy`). It builds a generic `EventWaitStep` body (a `StepBody` that mirrors stock `WorkflowCore.Primitives.WaitFor`: park with `ExecutionResult.WaitForEvent` while `!EventPublished`, resume with `Next` once published), binding `EventName` (literal) and `EventKey` (literal-or-binder-path from `Data`, per ADR-0005).

Crucially, `waitFor` is a **leaf, not a branch point.** Stock `WaitFor` resumes with `ExecutionResult.Next()` — `OutcomeValue` is null — so there is nothing for this engine's branch machinery (which routes on the body's emitted `OutcomeValue`) to match. Instead, `EventWaitStep` writes the resumed `EventData` into workflow `Data` at an `outputPath` (reusing the same simple-location writer `SchemaStep.WriteOutput` uses — extracted to a shared helper so the proven write path is not duplicated), then continues via `next`. **Branching on the verdict is therefore a downstream step** — an existing `SchemaStep` with `outcomes`/`outcomeFrom` (or an `if`) that reads the landed payload. This keeps the shape agent-agnostic and reusable for *any* external await, and reuses branch machinery that already exists and is already tested. `waitFor` rejects `do`/`outcomes` (it is a leaf pause with a payload write, not a container or branch point), mirroring `DelayStrategy`'s shape validation.

The **launch** needs **no new engine code**: it is a plain `SchemaStep` whose body is service-provided (below), registered through the existing DI-constructed step model. `ErrorBehavior = Terminate` is available on it the same way it is on any plain `SchemaStep` — an explicit `onError` block in JSON (`OnErrorApplier`) — it is not forced automatically the way the container shape strategies (`if`/`while`/`delay`/`schedule`/`recur`/`waitFor`) force it on themselves. **As shipped, `triage-workflow.json`'s `launch` step declares no `onError`**, so a throw from `KataLaunchStep` currently falls through to workflow-core's own native default (uncapped `Retry` — the ADR-0009 trap), not `Terminate`. This is a known gap in slice 1, not a claim this design closes for free; closing it is one JSON line (`"onError": { "behavior": "terminate" }`) away whenever it is prioritized.

### Service subtree (`Shokunin` service) — everything that knows about kata

- **`KataLaunchStep`** — a `SchemaStep` (DI-registered). Binds the run-spec input DTO (`task`, `workdir`, `skills`, `maxTurns`, `timeoutSecs`), computes the correlation key, calls `IKataLauncher.Launch(spec, key)`, writes the key into `Data` (so the following `waitFor` binds `EventKey` from it), and returns. Input DTO is templated from workflow `Data` so a triage step injects the alert into the task. (The nested `leash` object is kata's own run-spec-file shape, assembled by `KataRunSpecWriter` from these flat fields when writing the file kata reads — the C# input DTO itself is flat, not nested.)
- **`IKataLauncher`** and its **in-process runner** implementation — spawns the `kata` binary, drives it to its terminal event, reads `result.json` from the run's `workdir` plus the process exit code, assembles the **outcome DTO** — both halves: the exit-code outcome (`completed`/`budget`/`timeout`/`turnCap`/`cancelled`/`error`) and the `result.json` verdict (`severity`/`recommendedAction`) — and calls `host.PublishEvent("kata.done", key, outcome)`. For slice 1 the runner lives and dies with the host process (no durable queue).

So the branch reads the outcome DTO the `waitFor` resumed into `Data`: "it finished and decided X" or "it blew the budget." The `result.json` schema is a service-owned contract; the engine never sees it.

## The correlation key

The key must be unique per instance-plus-step so two concurrent kata launch/wait pairs never cross wires, and it must be identical on both sides (the `waitFor` subscription and the `PublishEvent`). It is derived deterministically from the workflow instance id and the launch step id, computed in `KataLaunchStep`, and stored in `Data` so the following `waitFor` step binds its `EventKey` from it and the runner publishes to the same value. Because the launch is its own step, once it *completes* workflow-core never re-runs it — so the common recovery case (crash while parked on the `waitFor`) does not re-launch. The residual window is narrow and inherent: a crash *after* the spawn side effect but *before* the launch pointer is persisted complete re-runs the launch and double-spawns. That is workflow-core's at-least-once step property — the same exactly-once-side-effect wall as the lock memo — and slice 1's read-only-kata constraint is what makes it tolerable. In slice 1, without a durable queue, a crash before `PublishEvent` still orphans the run (see deliberate gaps).

## Data flow

```mermaid
sequenceDiagram
  participant T as Test/host (programmatic start)
  participant WF as Shokunin workflow instance
  participant L as KataLaunchStep
  participant R as In-process runner (IKataLauncher)
  participant K as kata binary
  T->>WF: StartWorkflow(triage, {alert})
  WF->>L: execute launch step
  L->>L: bind input DTO, compute key
  L->>R: Launch(spec, key)
  R->>K: spawn kata run
  L-->>WF: return (step done)
  WF->>WF: WaitFor("kata.done", key) — PARK
  K->>K: agent runs, writes result.json
  K-->>R: terminal event + exit code
  R->>R: read result.json + exit code
  R->>WF: PublishEvent("kata.done", key, outcome)
  WF->>WF: resume, bind outcome DTO
  WF->>WF: branch on verdict
```

Trigger for slice 1 is a **programmatic start** from a test — no external trigger yet. Alert webhooks and file-upload watchers are later slices.

## The first use case: triage-branches

Chosen over file-summarize because it exercises the thing worth proving — branch-on-verdict.

1. A workflow starts with an alert payload in `Data` (programmatic start).
2. A launch step plus a `waitFor` step run a **triage kata**: task templated with the alert, `skills = ["triage-alert"]`, read-only leash. The kata investigates and writes `result.json`: `{ "severity": "high|medium|low", "recommendedAction": "escalate|auto-remediate|ignore" }`.
3. Shokunin binds the verdict and branches:
   - `severity = high` -> an **escalate** branch.
   - otherwise -> an **auto-remediate** branch.
4. **In slice 1 both branches only record the decision** ("would escalate to on-call", "would run remediate kata X") — they do not perform a live side effect. See read-only constraint below.

## Error handling and the deliberate gaps

Slice 1 is deliberately thin. These are choices, recorded so they are not surprises.

**No deadline on the `WaitFor`.** If a kata dies without publishing (crash, hang, killed process), the workflow parks **forever** and must be manually terminated or restarted via the host API. Accepted: slice 1 has no production traffic and one consumer. The deadline (pair `WaitFor` with the existing schedule primitive) is a small additive change deferred until the failure-injection harness proves it is needed.

**Read-only katas only.** Because recovery is "terminate and restart", and restarting a workflow whose launch step already fired a *mutating* kata would re-fire the mutation, slice 1 runs only read-only katas (triage, summarize). The escalate/auto-remediate branches record a decision; they do not act. A live mutating remediate kata waits for the durable-queue slice.

**The publish-before-subscribe race is the one real correctness risk, and it is non-negotiable to test.** With no deadline, a hang is the *only* failure signal — so we must be certain a hang means "kata died", never "the event was dropped on a successful run". If the runner calls `PublishEvent` before the `WaitFor` subscription is committed, workflow-core's event matching (subscription `EffectiveDate` versus event time) decides whether that event is held for the late subscriber or dropped on the floor. A dropped event parks a *successful* run forever — a silent hang, exactly the class of decompiled-internals trap the engine's CLAUDE.md warns lives here. This must be pinned by a behavior test that publishes *before* subscribing and asserts the instance still resumes, and if workflow-core drops it, the launch/subscribe ordering (or `EffectiveDate`) is adjusted until the behavior is correct.

## Testing strategy

Behavior tests only — assert observable outcomes, never internal counters (the engine's standing discipline; a green suite here has shipped fake-green before).

1. **Publish-before-subscribe race (non-negotiable).** Publish `kata.done` before the workflow reaches its `WaitFor`; assert the instance still resumes and branches. This is the test that keeps "no deadline" honest.
2. **Durable park and resume on Mongo.** Start a workflow to its `WaitFor`, confirm the instance is parked and persisted (scoped serializer handles the parked `Data`), publish the event, assert resume and correct branch. Mongo, not just in-memory.
3. **Branch-on-verdict.** A fake runner publishes a `high` verdict -> escalate branch; a `low` verdict -> auto-remediate branch. Assert the reached step.
4. **result.json binding.** A fake runner reads a fixture `result.json`; assert the output DTO binds `severity`/`recommendedAction` correctly, and that a malformed/missing file yields a defined `error` outcome (not a hang).
5. **Exit-code outcomes.** Non-zero exit codes (`122`/`124`/`125`) map to the outcome enum and are branchable.
6. **End-to-end against a real kata** (or kata's `fake-claude` test binary): programmatic start -> real launch -> real `result.json` -> resume -> branch. This is the thesis proof; it can use `fake-claude` in CI and a real `claude` locally.

## Deferred to later slices (explicitly not slice 1)

- **A deadline on the wait** — the day a stuck workflow actually bites.
- **Durable run-queue plus orphan recovery** — so a host crash *resumes/relaunches* the kata instead of orphaning it. This is the increment the failure-injection harness is designed to justify; building it before the harness shows the need is guessing. It is also where side-effect exactly-once resurfaces (fencing plus renewal do not buy it — see the distributed-lock memo).
- **Live mutating remediate katas — the acting slice that completes real service #1** — gated on the durable queue and the failure-injection harness. This is not optional polish; per the scoping commitment above, service #1 is not "done" until this lands.
- **Real triggers** — alert webhook and file-upload watcher, in the service.
- **Extending kata with a frozen `run.result` event** — cleaner than the file convention, but a two-repo change to a frozen contract.

## Kill switches

- If the race test cannot be made green against workflow-core's public event API, the event model is a wall (per ADR-0002's no-fork rule) — stop and redesign the runner seam, do not fork.
- If binding a real agent's `result.json` proves too brittle in practice (schema drift run to run), the verdict channel is wrong — revisit the `run.result` event route before adding more use cases.

## ADR follow-up

Done: **`docs/adr/0014-kata-orchestration-waitfor-shape.md`** distills the load-bearing decisions as implemented (a generic `waitFor` shape on the stock `WaitFor` primitive — the engine stays agent-agnostic; kata orchestration composed as `SchemaStep` launch plus `waitFor` rather than a bespoke engine shape; verdict via a service-owned `result.json`; park-on-event over blocking; slice-1 deliberate gaps). ADRs record settled decisions; this spec drove the implementation plan.
