# Activity Spine (Slice A) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the first production `IActivityLauncher` and the generic activity bridge so a statechart state's activity runs as a real durable workflow whose completion feeds back as the next event, proven on the `feature` domain against real Postgres.

**Architecture:** The runtime already calls `IActivityLauncher.Launch(activityId, entity)` from `EnterStateStep` (the ADR-0014 side-effecting half of a transition); every implementation today is a test double. This slice fills that seam with a real launcher that starts the activity's own Shokunin workflow and arms a generic bridge, mirroring the proven `EscalationTimerWorkflow`/`EscalationBridgeWorkflow` pair. The bridge reads the finished activity's terminal output `{ "event": ..., "payload": ... }` and calls `IStatechartDispatcher.Dispatch` off-stack. The completion-detection mechanism (in-memory lifecycle subscriber vs. durable completion event) is unproven and is settled by a throwaway spike before the launcher and bridge are built.

**Tech Stack:** .NET 10, workflow-core 3.14.0 (unmodified), Newtonsoft.Json, EF Core / Postgres (`EfEntityStore`), xUnit + FluentAssertions, Testcontainers Postgres (`PostgresFixture`).

**Spec:** `docs/superpowers/specs/2026-08-22-activity-spine-and-second-domain-design.md` (Slice A only; Slice B / `bonsai` and the HTTP intake surface are explicitly out of scope and planned separately after the spike).

## Global Constraints

- **.NET 10; SDK pinned `10.0.102`** in `global.json` (the machine default has a `dotnet sln add` bug).
- **Build and test with `dotnet test Shokunin.sln -maxcpucount:1`** — the `-maxcpucount:1` is required, not optional (two ephemeral stores contending under MSBuild parallelism is a real flake source). To run one project: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests -maxcpucount:1`.
- **Never fork workflow-core (ADR-0002).** Every customization goes through public extension points. If a capability cannot be reached through the public API, that is a wall to surface and design around, not a fork to cut.
- **Behavior tests only.** Assert observable state — the persisted entity row, the store and transition-log contents, published events, a parked observer workflow's landing — never an internal call counter. A green suite here has shipped fake-green before.
- **Real Postgres.** Tests use `IClassFixture<PostgresFixture>`, `TestDb.NewIsolatedConnectionString(_fixture.ConnectionString)` for an isolated database per test, and `StatechartDbContext.Database.EnsureCreated()` once per host before driving anything.
- **The DI-registration footgun (Plan 2 Task 4).** Every hand-built, DI-dependent step type a workflow references MUST be registered explicitly (`services.AddTransient<TStep>()`), or workflow-core SILENTLY STALLS the instance (no error, pointer stuck `Running`). Every workflow definition MUST be registered (`registry.RegisterWorkflow(...)`) or `StartWorkflow` throws for an unknown id.
- **Hand-built steps set `ErrorBehavior = WorkflowErrorHandling.Terminate` (ADR-0009).** workflow-core's default is uncapped `Retry`; a hand-built step that omits `ErrorBehavior` inherits that trap.
- **Off-stack dispatch invariant (ADR-0022/0023).** An activity's completion dispatches the next event OFF-STACK (on the host's own threads), never synchronously within the launching transition run, or the non-reentrant per-entity lock self-deadlocks on its own key. Pinned by `OffStackDispatchInvariantTests`.
- **US English; markdown with no hard word wraps (one line per paragraph).**

---

## Phase 1 — execute now (fully concrete)

Task 1 is a throwaway spike whose output is a decision; Task 2 is mechanism-independent groundwork safe to build regardless of the spike's outcome. **Stop after Task 1 for a decision checkpoint** before Phase 2 is detailed.

### Task 1: Completion-detection spike (throwaway)

**Purpose:** Settle how a generic bridge learns "activity instance X completed, here is its terminal output," through workflow-core's public API, on real Postgres — and characterize the durability of the leading mechanism. This is a spike: the probe code is throwaway; the kept output is a recorded decision plus its durability evidence. Do not build the launcher or bridge until this reports.

**Files:**
- Create (throwaway): `engine/tests/Shokunin.Statecharts.Durable.Tests/spikes/ActivityCompletionDetectionSpikeTests.cs`
- Reference (do not modify): `engine/src/Shokunin.Statecharts/Durable/EscalationBridgeWorkflow.cs`, `EscalationTimerWorkflow.cs` (the durable-event pattern to fall back to), `engine/tests/Shokunin.Statecharts.Durable.Tests/DispatcherLifecycleTests.cs` (`BuildHost` template, `PostgresFixture`, `TestDb`).

**The two candidate mechanisms:**
- **(A) In-memory lifecycle subscriber** — subscribe to workflow-core's `ILifeCycleEventHub` for a `WorkflowCompleted` event, read the completed instance's terminal `Data` via `IPersistenceProvider.GetWorkflowInstance(id)`, extract `{ event, payload }`, dispatch off-stack. Simplest, but the hub is transient: a completion published with no subscriber attached is lost.
- **(B) Durable completion event** — the activity's completion becomes a durable published event a bridge `waitFor`s, exactly like `EscalationTimerWorkflow` → `EscalationBridgeWorkflow`. Survives publish-before-subscribe and host restart, at the cost of the activity (or a generic wrapper) emitting the event.

- [ ] **Step 1: Probe mechanism (A) — does the hub deliver completion + terminal data at all?**

Build a host via the `DispatcherLifecycleTests.BuildHost` pattern (Postgres persistence, `EnsureCreated`). Register a trivial one-step activity workflow whose single step writes terminal `Data` `{ "event": "spike.done", "payload": { "n": 1 } }`. Resolve `ILifeCycleEventHub`, subscribe to its lifecycle events, `StartWorkflow` the activity, and in the subscriber capture the completed instance id.

```csharp
var hub = provider.GetRequiredService<ILifeCycleEventHub>();
var completed = new TaskCompletionSource<string>();
hub.Subscribe(evt => { if (evt is WorkflowCompleted c) completed.TrySetResult(c.WorkflowInstanceId); });
host.Start();
var id = await host.StartWorkflow("spike-activity", new JObject());
var completedId = await completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
var instance = await persistence.GetWorkflowInstance(completedId);
var outcome = (JObject)instance.Data; // expect {event, payload} readable here
```

- [ ] **Step 2: Run it and record what the public API actually exposes**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter FullyQualifiedName~ActivityCompletionDetectionSpike -maxcpucount:1`
Record concretely: does `ILifeCycleEventHub` exist and fire a completion event with a usable instance id? Is the terminal `{event, payload}` readable from the persisted instance at that point? Note the exact event type name and namespace (the API surface differs across workflow-core versions — verify against 3.14.0, do not assume).

- [ ] **Step 3: Probe the durability of (A) — the crash window**

Add a probe that reproduces "completion fires while nothing is listening": start the activity and let it complete with NO subscriber attached (or subscribe only after completion), then attach and assert whether the completion is recoverable. Equivalently, complete an activity, dispose the host, build a fresh host, and assert whether the fresh host re-delivers or lets you reconcile the un-dispatched outcome. This is the RED probe: if a completed-but-un-dispatched activity's outcome cannot be recovered, mechanism (A) alone loses events across a crash and is disqualified as the sole path.

- [ ] **Step 4: If (A) fails durability, probe mechanism (B)**

Confirm the fallback is reachable with no new grammar: an activity whose terminal step is a `PublishEventStep` publishing a durable completion event keyed by a correlation key, and a bridge (`EventWaitStep` → a dispatch step) that resumes and calls `Dispatch` — structurally identical to `EscalationBridgeWorkflow`. The open sub-question to record: can the completion event be attached generically (so a domain author does not hand-write it in every activity), or does it require a convention step in each activity definition?

- [ ] **Step 5: Record the decision and delete the probe**

Write a short "Spike findings" note (decision + durability evidence + the exact API names observed) into this plan file under Task 1, or as a dated note in the spec. Choose the mechanism: (A) if its durability holds or a cheap reconciliation sweep closes the gap; (B) if (A) loses events. Then delete `spikes/ActivityCompletionDetectionSpikeTests.cs`.

```bash
git rm engine/tests/Shokunin.Statecharts.Durable.Tests/spikes/ActivityCompletionDetectionSpikeTests.cs
git add docs/superpowers/plans/2026-08-22-activity-spine-slice-a.md
git commit -m "spike: settle activity completion-detection mechanism (findings recorded)"
```

**CHECKPOINT — stop here.** Report the decision to the human. Phase 2's launcher and bridge tasks (3 and 4) are finalized against the chosen mechanism; do not write their implementation before this reports.

### Task 2: Feature activities as data (mechanism-independent)

**Purpose:** Author `feature`'s activities as real Shokunin workflow definitions that emit their outcome in terminal output `{ "event": ..., "payload": ... }`, and prove each runs to completion and produces the right outcome — in isolation, needing no bridge or launcher. Safe to build before or in parallel with the spike.

**Design note (records a real change, not a silent drop):** the existing `ChainingActivityLauncher` hardcodes "build fails once, then succeeds" — stateful C# a data-only activity cannot reproduce. Real `feature` activities emit deterministic success outcomes (`build.succeeded`, `test.passed`, `deploy.succeeded`), so the downstream integration test (Task 5) proves the STRAIGHT-LINE lifecycle. The `build.failed` retry loop stays proven by the existing scripted `DispatcherLifecycleTests` and is not re-proven here. These `feature` activities are Slice A scaffolding — they use small test-project step bodies, exactly as every loader test defines its own step types (`DecideBranchStep`, `MarkShipStep`); the "domain ships as pure data" bar belongs to Slice B, not here.

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/fixtures/build-wf.json`, `test-wf.json`, `deploy-wf.json`
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/EmitOutcomeStep.cs` (a small test-project `SchemaStep` that writes a constant `{ event, payload }` outcome)
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/FeatureActivityDefinitionTests.cs`

**Interfaces:**
- Produces: three registrable activity workflow definitions loaded from JSON via `ShokuninDefinitionLoader.Load(json)` under ids `build-wf`, `test-wf`, `deploy-wf`; each completes with terminal `Data` containing `event` (string) and optional `payload` (object). `EmitOutcomeStep` is registered in the loader's `IStepTypeRegistry` under stepType `emit-outcome`.

- [ ] **Step 1: Write the failing test**

```csharp
[Fact]
public async Task Build_wf_runs_and_emits_build_succeeded_terminal_outcome()
{
    var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);
    using var provider = BuildHost(connectionString); // loader plumbing + emit-outcome stepType + Postgres
    using (var s = provider.CreateScope())
        s.ServiceProvider.GetRequiredService<StatechartDbContext>().Database.EnsureCreated();

    var host = provider.GetRequiredService<IWorkflowHost>();
    var registry = provider.GetRequiredService<IWorkflowRegistry>();
    var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
    var persistence = provider.GetRequiredService<IPersistenceProvider>();
    registry.RegisterWorkflow(loader.Load(File.ReadAllText(Path.Combine("fixtures", "build-wf.json"))));
    host.Start();
    try
    {
        var id = await host.StartWorkflow("build-wf", new JObject { ["entityId"] = "f1" });
        var instance = await Poll.UntilComplete(persistence, id, TimeSpan.FromSeconds(20));
        instance.Status.Should().Be(WorkflowStatus.Complete);
        ((JObject)instance.Data)["event"]!.Value<string>().Should().Be("build.succeeded");
    }
    finally { host.Stop(); }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter Build_wf_runs -maxcpucount:1`
Expected: FAIL — `emit-outcome` stepType unregistered / `build-wf.json` missing.

- [ ] **Step 3: Write `EmitOutcomeStep` and the activity JSON**

`EmitOutcomeStep : SchemaStep<JObject, JObject>` whose `Execute` returns the step's configured constant outcome (bound from the definition), written to the workflow's terminal `Data`. `build-wf.json` is a one-step v1 envelope: `{ "id": "build-wf", "version": 1, "steps": [ { "id": "emit", "stepType": "emit-outcome", "input": { "event": "build.succeeded" }, "outputPath": "$" } ] }`. Mirror the envelope shape in `DurableTransitionTests.ActivityLaunchObserverJson` and follow the binding contract in `LoaderLeafTests`. Author `test-wf.json` (`test.passed`) and `deploy-wf.json` (`deploy.succeeded`) the same way.

- [ ] **Step 4: Run to verify it passes**

Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter FeatureActivityDefinition -maxcpucount:1`
Expected: PASS for all three activities (add a `test-wf`/`deploy-wf` case mirroring Step 1).

- [ ] **Step 5: Commit**

```bash
git add engine/tests/Shokunin.Statecharts.Durable.Tests/fixtures/*-wf.json \
        engine/tests/Shokunin.Statecharts.Durable.Tests/EmitOutcomeStep.cs \
        engine/tests/Shokunin.Statecharts.Durable.Tests/FeatureActivityDefinitionTests.cs
git commit -m "feat(statecharts): feature activities as real Shokunin workflow definitions"
```

---

## Phase 2 — finalize against the spike's decision (specified now, TDD steps completed after Task 1)

Tasks 3–5 are specified here at the interface, behavior, and assertion level — all knowable now. The one part that genuinely depends on Task 1 is the bridge's completion-detection internals (Task 4), and the launcher's arming call that pairs with it (Task 3). Complete their concrete TDD steps once Task 1 reports; do not write completion-detection code against an unproven mechanism.

### Task 3: `WorkflowActivityLauncher` + the activity seed contract

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/WorkflowActivityLauncher.cs`
- Reference: `engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs:59` (the existing `_launcher.Launch(activityId, entity)` call — unchanged), `EnterStateStep.cs:99-116` (the `StartWorkflow` + arm-bridge pattern to mirror).
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/WorkflowActivityLauncherTests.cs`

**Interfaces:**
- Consumes: `IActivityLauncher.Launch(string activityId, EntityInstance entity)` (existing seam); `IWorkflowHost.StartWorkflow`; the mechanism Task 1 selected.
- Produces: `WorkflowActivityLauncher : IActivityLauncher`, registered `services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>()` in the production wiring in place of any scripted double. **Seed contract:** `Launch` starts the activity via `StartWorkflow(activityId, seed)` where `seed` is a `JObject` `{ "entityId": entity.Id, "data": entity.Data }` — the activity reads what it needs from `data` and stays an ordinary Shokunin workflow. Under mechanism (B) it also arms the bridge, correlated by a key derived from `entity.Id` plus the launched instance id.

**Behavior to assert (observable):** launching `build-wf` for entity `f1` starts a real `build-wf` instance seeded with `entityId=f1` (observe via the started instance's persisted `Data`, not a counter); the call returns promptly (does not block on the activity), preserving the off-stack invariant.

- [ ] **Step 1–5:** finalize TDD steps against Task 1's mechanism (write failing seed-contract test → run red → implement `Launch` → run green → commit). The seed-contract half is mechanism-independent and may be written immediately; the arm-bridge half is completed with Task 4.

### Task 4: The generic activity bridge (form settled by Task 1)

**Files (mechanism-dependent — one of):**
- Mechanism (A): `engine/src/Shokunin.Statecharts/Durable/ActivityCompletionSubscriber.cs` — a hosted `ILifeCycleEventHub` subscriber that, on an activity instance's completion, reads terminal `{event, payload}` and calls `Dispatch` off-stack, plus a startup reconciliation sweep for completed-but-un-dispatched activities if Task 1 found the crash-window gap.
- Mechanism (B): `engine/src/Shokunin.Statecharts/Durable/ActivityBridgeWorkflow.cs` + `ActivityOutcomeDispatchStep.cs` — structurally mirroring `EscalationBridgeWorkflow` + `EscalationDispatchStep`: a two-step `EventWaitStep` → dispatch definition registered under a stable id, parking on the activity's durable completion event and calling `Dispatch` on resume.
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/ActivityBridgeTests.cs`

**Interfaces:**
- Consumes: the completed activity instance's terminal `Data` `{ "event": string, "payload": object? }`; `IStatechartDispatcher.Dispatch(entityId, new StateEvent(event, payload))`.
- Produces: an activity completion reliably becomes exactly one off-stack `Dispatch(entityId, StateEvent(event, payload))`. Hand-built steps set `ErrorBehavior = Terminate`; any new definition and DI-dependent step type is registered per the footgun constraint.

**Behavior to assert (observable):** a `build-wf` completing with `{ event: "build.succeeded" }` results in the entity receiving a `build.succeeded` event (observe the persisted entity row advancing / the transition log gaining the hop); dispatch happens off-stack (reuse the `OffStackDispatchInvariantTests` assertion shape); a crash between activity completion and dispatch recovers without a double dispatch (the durability property Task 1 characterized — assert the entity advances exactly once).

- [ ] **Step 1–5:** finalize TDD steps against Task 1's mechanism.

### Task 5: Feature on real activities — the durable integration proof

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/FeatureOnRealActivitiesTests.cs`
- Reference: `DispatcherLifecycleTests.cs` (the `BuildHost` + poll template to mirror), `fixtures/feature.statechart.json`.

**Interfaces:**
- Consumes: `WorkflowActivityLauncher` (Task 3), the bridge (Task 4), the `*-wf.json` activities (Task 2), `IStatechartDispatcher.Create`/`Dispatch`.
- Produces: none (top-level proof).

**Behavior to assert (observable):** register the statechart's `TransitionWorkflow`, the bridge/subscriber, and the three activity definitions; wire `WorkflowActivityLauncher` as the real `IActivityLauncher` (no scripted double on this path). `Create("f1", { title, riskLevel: "high" })` sits in `plan` (`WaitingOnHuman`). One `Dispatch("f1", "prd.approved")` then drives the entire straight-line lifecycle with NO further `Dispatch` calls from the test — every subsequent event comes from a real activity completing through the real bridge. Poll the persisted entity row and transition log until `state == "done"`; assert `Status == Completed` and the log contains, in order:

```
plan-prd.approved->build
build-build.succeeded->test      (high-risk guard routes build.succeeded -> test)
test-test.passed->deploy
deploy-deploy.succeeded->done
```

Note the `deploy` state declares a deadline, so `EnterStateStep` arms the escalation pair on entry; register `EscalationTimerWorkflow`/`EscalationBridgeWorkflow` and their step types (`PublishEventStep`, `EscalationDispatchStep`) as `DispatcherLifecycleTests` does, or the instance stalls. The deploy activity must complete before the deadline, so the timer no-ops via the epoch gate — a reused-feature check that comes for free.

- [ ] **Step 1: Write the failing integration test** (mirror `DispatcherLifecycleTests` `BuildHost`/poll; swap `ChainingActivityLauncher` for `WorkflowActivityLauncher`; register the three activities + the bridge).
- [ ] **Step 2: Run it to verify it fails** (before Tasks 3–4 land): `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter FeatureOnRealActivities -maxcpucount:1`.
- [ ] **Step 3: Make it pass** by completing Tasks 3–4.
- [ ] **Step 4: Run the whole durable suite green:** `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests -maxcpucount:1`.
- [ ] **Step 5: Commit.**

---

## Self-review

**Spec coverage (Slice A section by section):**
- "First production `WorkflowActivityLauncher`, slotting into the existing `EnterStateStep` seam" → Task 3.
- "The generic activity bridge (form settled by the spike), reads terminal `{event, payload}`, calls `Dispatch`" → Task 4, gated on Task 1.
- "The activity input/seed contract" → Task 3 (seed = `{entityId, data}`).
- "feature's activities authored as real Shokunin workflow definitions, `FeatureLifecycleTests` re-pointed to run them for real" → Task 2 (definitions) + Task 5 (the durable re-pointed lifecycle test; note it is a new durable test mirroring `DispatcherLifecycleTests`, since the durable feature lifecycle lives there, not in Plan 1's in-memory `FeatureLifecycleTests`).
- "throwaway spike that settles completion-detection through the public API, on real Postgres, before committing the rest" → Task 1.
- "Behavior tests only on real Postgres" → Global Constraints; every task asserts persisted/observable state.
- Out of scope (bonsai, HTTP intake, `Failed`/`TimedOut`) → none planned. Confirmed absent.

**Placeholder scan:** Tasks 1–2 carry full TDD steps and code. Tasks 3–5 carry exact files, interfaces, and assertions; their remaining internal steps are deliberately deferred to after Task 1 — a spec-mandated gate ("before a line of the plan is committed"), flagged as such, not a lazy TBD.

**Type consistency:** `IActivityLauncher.Launch(string, EntityInstance)`, `IStatechartDispatcher.Dispatch(string, StateEvent)`, `StateEvent(Type, Payload?, By?, ArmedSeq?)`, `ShokuninDefinitionLoader.Load(json)`, `IEntityStore.Load`/`.Log`, `Poll.UntilComplete` — all verified against the current source read during planning. Activity ids `build-wf`/`test-wf`/`deploy-wf` match `feature.statechart.json`'s `activity` names. Terminal-output keys `event`/`payload` are consistent across Tasks 2, 4, and 5.

## Execution note

Because Task 1 is a decision gate, execute Phase 1 first and STOP at the checkpoint. Return to this plan (writing-plans) to finalize the Task 3–4 TDD steps against the chosen mechanism before executing Phase 2.
