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

## Phase 2 — the real activity spine (mechanism settled by the Task 1 spike)

The spike settled the mechanism (findings in `docs/superpowers/specs/2026-08-22-activity-spine-and-second-domain-design.md`, "What the spike settled", and the retained probe `engine/tests/Shokunin.Statecharts.Durable.Tests/spikes/ActivityCompletionDetectionSpikeTests.cs` — the working reference for every workflow-core call below). Deployment is **>=2 pods from day one**, so the design is: a per-host lifecycle **subscriber** (fast path) over a periodic persistence **sweep** (source of truth), every outcome **armed with the launch epoch** so the existing per-entity distributed lock + epoch gate make double-dispatch idempotent, plus a minimal **`Failed`** path. Leader-elected sweep is **deferred** (efficiency only; safe because the sweep is idempotent) — do not build it here.

Correlation carrier: the launcher stamps `WorkflowInstance.Reference = "activity:{entityId}:{launchEpoch}"` (matching how `EnterStateStep` already uses `reference:` for the escalation pair). `WorkflowCompleted`/`WorkflowTerminated` carry `Reference`, so the subscriber and the sweep both identify activity completions and recover `(entityId, launchEpoch)` from it — no per-activity publish step, and transition/escalation instances (reference `null` or the escalation key) are skipped by the `"activity:"` prefix.

### Task 3: `ActivityConventions` + `WorkflowActivityLauncher`

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/ActivityConventions.cs`
- Create: `engine/src/Shokunin.Statecharts/Durable/WorkflowActivityLauncher.cs`
- Reference (read, do not modify): `EnterStateStep.cs:59` (the `_launcher.Launch(activityId, entity)` seam — `entity.Seq` at that point IS the entry/launch epoch), `EnterStateStep.cs:101-105` (the `_host.StartWorkflow(id, JObject, reference: key)` call shape to reuse).
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/WorkflowActivityLauncherTests.cs`

**Interfaces:**
- Consumes: `IActivityLauncher.Launch(string activityId, EntityInstance entity)` (existing seam); `IWorkflowHost.StartWorkflow(string, object, string reference)`.
- Produces: `ActivityConventions` (the reference format + reserved `FailedEvent`, consumed by Tasks 4/5/6):

```csharp
public static class ActivityConventions
{
    public const string ReferencePrefix = "activity:";
    public const string FailedEvent = "activity.failed";   // reserved; Task 4 gives it terminal meaning

    public static string BuildReference(string entityId, long launchEpoch) =>
        $"{ReferencePrefix}{entityId}:{launchEpoch}";

    // LastIndexOf(':') so an entityId that itself contains ':' still parses.
    public static bool TryParseReference(string? reference, out string entityId, out long launchEpoch)
    {
        entityId = ""; launchEpoch = 0;
        if (reference is null || !reference.StartsWith(ReferencePrefix, StringComparison.Ordinal)) return false;
        var rest = reference[ReferencePrefix.Length..];
        var i = rest.LastIndexOf(':');
        if (i <= 0) return false;
        entityId = rest[..i];
        return long.TryParse(rest[(i + 1)..], out launchEpoch);
    }
}
```

  And `WorkflowActivityLauncher : IActivityLauncher`, registered `services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>()`:

```csharp
public sealed class WorkflowActivityLauncher : IActivityLauncher
{
    private readonly IWorkflowHost _host;
    public WorkflowActivityLauncher(IWorkflowHost host) => _host = host;

    public async Task Launch(string activityId, EntityInstance entity)
    {
        var seed = new JObject { ["entityId"] = entity.Id, ["data"] = entity.Data };
        // entity.Seq here == the entry epoch EnterStateStep just wrote (the launch epoch).
        await _host.StartWorkflow(
            activityId, seed,
            reference: ActivityConventions.BuildReference(entity.Id, entity.Seq)).ConfigureAwait(false);
    }
}
```

- [ ] **Step 1: Write the failing test.** Build a Postgres host mirroring `DurableTransitionTests.BuildHost` loader plumbing, register `build-wf` (Task 2's fixture) and `WorkflowActivityLauncher` as `IActivityLauncher`. Call `Launch("build-wf", entity)` for an entity with `Id="f1"`, `Seq=3`; poll persistence for the started instance and assert observable state:

```csharp
[Fact]
public async Task Launch_starts_the_activity_seeded_and_referenced_with_entity_and_epoch()
{
    // ... BuildHost + EnsureCreated + host.Start(); register build-wf + launcher ...
    var entity = new EntityInstance { Id = "f1", EntityType = "feature", State = "build",
        Status = EntityStatus.InProgress, Data = new JObject { ["title"] = "x" }, Seq = 3 };
    await launcher.Launch("build-wf", entity);

    // Find the started build-wf instance via persistence and assert its Reference + seed.
    var inst = await PollForInstance(persistence, r =>
        r.WorkflowDefinitionId == "build-wf" &&
        r.Reference == "activity:f1:3", TimeSpan.FromSeconds(15));
    inst.Should().NotBeNull();
    var seed = inst!.Data as JObject ?? JObject.FromObject(inst.Data);
    seed["entityId"]!.Value<string>().Should().Be("f1");
}
```

- [ ] **Step 2: Run it, verify it fails** — `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter WorkflowActivityLauncher -maxcpucount:1` (FAIL: types missing).
- [ ] **Step 3: Implement** `ActivityConventions` and `WorkflowActivityLauncher` as above. `PollForInstance` is a small helper querying `persistence.GetWorkflowInstances(null, null, null, null, 0, 100)` until the predicate matches (mirror the spike's polling).
- [ ] **Step 4: Run it, verify it passes.**
- [ ] **Step 5: Commit** (`git add` the two src files + the test; commit `feat(statecharts): WorkflowActivityLauncher — launch activity seeded + epoch-referenced`).

### Task 4: The minimal `Failed` path in `ApplyTransitionStep`

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs` (the `if (transition is null)` block, lines 79-90).
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/ActivityFailureMarkTests.cs`

**Interfaces:**
- Consumes: `ActivityConventions.FailedEvent` (Task 3); the existing `store.SaveWithLog(entity, record)` and `TransitionRecord(entityId, seq, from, event, when, to, by, at)` (read `ApplyTransitionStep.cs:119-130`).
- Produces: a reserved `activity.failed` event that matches no domain transition marks the entity `EntityStatus.Failed` (seq-fenced write + log), instead of the current silent no-op. A domain that *does* author `on: { "activity.failed": ... }` still routes normally (that resolves above and this branch is never reached) — this is the fallback that turns a dead activity into a visible terminal state instead of a silent stall.

- [ ] **Step 1: Write the failing test.** Seed an entity in an activity state with NO `activity.failed` transition; dispatch an armed `activity.failed`; assert `Failed` + advanced seq + logged; and (regression) a NORMAL unmatched event still no-ops:

```csharp
[Fact]
public async Task Reserved_activity_failed_with_no_transition_marks_entity_Failed()
{
    // entity "e1" seeded in state "build" (feature.statechart.json has no build->activity.failed edge), Seq=1
    await dispatcher.Dispatch("e1", new StateEvent(ActivityConventions.FailedEvent, ArmedSeq: 1));
    var e = Load("e1");
    e.Status.Should().Be(EntityStatus.Failed);
    e.Seq.Should().Be(2);
    Log("e1").Should().ContainSingle(r => r.Event == "activity.failed" && r.From == "build" && r.To == "build");
}

[Fact]
public async Task Normal_unmatched_event_still_no_ops()   // regression guard for the existing branch
{
    await dispatcher.Dispatch("e2", new StateEvent("bogus.event"));   // no ArmedSeq -> not gated
    var e = Load("e2");
    e.Status.Should().Be(EntityStatus.InProgress);   // unchanged
    e.Seq.Should().Be(1);
}
```

Add a THIRD test — the no-relaunch guard (the defect this task's `PostWriteSeq = null` prevents): seed an entity in `build` (a state WITH an activity, `build-wf`) at `Seq=1`, wire a recording `IActivityLauncher` that counts launches, dispatch armed `activity.failed`, and assert BOTH that the entity is `Failed` AND that the launcher recorded ZERO launches — proving `EnterStateStep` did not re-launch the failed activity.

- [ ] **Step 2: Run it, verify the first test fails** (entity stays unchanged — the current no-op).
- [ ] **Step 3: Implement.** In `ApplyTransitionStep.RunAsync`, inside `if (transition is null)`, BEFORE the existing no-op body, add:

```csharp
if (input.Type == ActivityConventions.FailedEvent)
{
    // Activity died with no domain transition for it: mark the entity Failed (detection + terminal
    // mark) rather than leave it silently stuck. Seq-fenced write + log, same pattern as the happy
    // path below; the entity stays in the state it failed in.
    var failFrom = entity.State;
    var failSeq = entity.Seq;
    entity.Status = EntityStatus.Failed;
    entity.ClosedAt = _clock();
    store.SaveWithLog(entity, new TransitionRecord(
        input.EntityId, failSeq, failFrom, input.Type, null, failFrom, input.By, _clock()));
    // MUST be null, NOT failSeq+1: nothing new was ENTERED (the entity stays in the state it failed
    // in), so EnterStateStep must no-op. Setting PostWriteSeq would make EnterStateStep RE-LAUNCH the
    // failed state's activity on an entity now marked Failed — an infinite failure loop. Any escalation
    // timer still armed for this state no-ops on the epoch gate (seq already advanced), so null is safe.
    input.PostWriteSeq = null;
    _logger.LogWarning(
        "Activity failed for entity {EntityId} in state {State}; marked Failed (seq {Seq}->{New}).",
        input.EntityId, failFrom, failSeq, failSeq + 1);
    return ExecutionResult.Next();
}
```

  (The existing unhandled-event no-op — `StampUnhandled`, `PostWriteSeq = null`, `return` — stays as the `else` path unchanged.)
- [ ] **Step 4: Run both tests green,** then the whole durable suite green (`-maxcpucount:1`) — this touches production runtime, so prove no regression.
- [ ] **Step 5: Commit** (`feat(statecharts): reserved activity.failed marks entity Failed (minimal failure path)`).

### Task 5: `ActivityOutcomeDispatcher` + `ActivityLifecycleSubscriber` (the fast path)

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/ActivityOutcomeDispatcher.cs` (shared by this task and Task 6's sweep).
- Create: `engine/src/Shokunin.Statecharts/Durable/ActivityLifecycleSubscriber.cs`
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/FeatureOnRealActivitiesTests.cs`
- Reference: the spike (`spikes/ActivityCompletionDetectionSpikeTests.cs` — the `hub.Subscribe`, settle-poll, and `GetWorkflowInstance` calls), `DispatcherLifecycleTests.cs` (host wiring + poll template).

**Interfaces:**
- Consumes: `IPersistenceProvider.GetWorkflowInstance(string, CancellationToken)`, `ILifeCycleEventHub.Subscribe(Action<LifeCycleEvent>)`, `WorkflowCore.Models.LifeCycleEvents.{WorkflowCompleted,WorkflowTerminated}`, `IStatechartDispatcher.Dispatch`, `ActivityConventions` (Task 3), `ActivityConventions.FailedEvent` semantics (Task 4).
- Produces: `ActivityOutcomeDispatcher` with `Task DispatchCompletion(string instanceId, string entityId, long launchEpoch)` and `Task DispatchFailure(string entityId, long launchEpoch)`; `ActivityLifecycleSubscriber` with `void Subscribe()` (call once at host setup). Both registered singletons.

```csharp
public sealed class ActivityOutcomeDispatcher   // shared fast-path + sweep dispatch logic
{
    private readonly IPersistenceProvider _persistence;
    private readonly IStatechartDispatcher _dispatcher;
    private readonly ILogger<ActivityOutcomeDispatcher> _logger;
    // ctor injects the three

    public async Task DispatchCompletion(string instanceId, string entityId, long launchEpoch)
    {
        // Settle-poll: the WorkflowCompleted notification precedes the terminal commit (spike §2),
        // so never trust the first read. (When called from the sweep the instance is already Complete,
        // so this returns immediately.)
        var inst = await _persistence.GetWorkflowInstance(instanceId, CancellationToken.None);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (inst.Status != WorkflowStatus.Complete && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            inst = await _persistence.GetWorkflowInstance(instanceId, CancellationToken.None);
        }
        var data = inst.Data as JObject ?? JObject.FromObject(inst.Data);
        var evt = data["event"]?.Value<string>();
        if (evt is null) { _logger.LogWarning("Activity {Id} completed with no 'event' in terminal Data.", instanceId); return; }
        // ARMED with the launch epoch -> the epoch gate makes a duplicate (sweep vs live, or two pods) idempotent.
        await _dispatcher.Dispatch(entityId,
            new StateEvent(evt, data["payload"] as JObject, ArmedSeq: launchEpoch)).ConfigureAwait(false);
    }

    public Task DispatchFailure(string entityId, long launchEpoch) =>
        _dispatcher.Dispatch(entityId, new StateEvent(ActivityConventions.FailedEvent, ArmedSeq: launchEpoch));
}

public sealed class ActivityLifecycleSubscriber
{
    private readonly ILifeCycleEventHub _hub;
    private readonly ActivityOutcomeDispatcher _outcomes;
    // ctor injects both

    public void Subscribe() => _hub.Subscribe(OnEvent);   // call once at host setup (before or after host.Start)

    private void OnEvent(LifeCycleEvent e)
    {
        // Off-stack (Task.Run): the per-entity lock is non-reentrant; dispatch must never run on the
        // hub's callback stack synchronously (OffStackDispatchInvariantTests). Best-effort: any drop
        // here is reconciled by the periodic sweep (Task 6).
        if (e is WorkflowCompleted c && ActivityConventions.TryParseReference(c.Reference, out var id, out var ep))
            _ = Task.Run(() => _outcomes.DispatchCompletion(c.WorkflowInstanceId, id, ep));
        else if (e is WorkflowTerminated t && ActivityConventions.TryParseReference(t.Reference, out var fid, out var fep))
            _ = Task.Run(() => _outcomes.DispatchFailure(fid, fep));
    }
}
```

- [ ] **Step 1: Write the failing integration test** — the marquee single-host proof. Mirror `DispatcherLifecycleTests.BuildHost`, but wire `WorkflowActivityLauncher` as `IActivityLauncher` (NOT `ChainingActivityLauncher`), register the three `*-wf.json` activities (Task 2) + `TransitionWorkflow` + `EscalationTimerWorkflow`/`EscalationBridgeWorkflow` (+ `PublishEventStep`/`EscalationDispatchStep`, or `deploy`'s deadline stalls), construct `ActivityOutcomeDispatcher` + `ActivityLifecycleSubscriber` and call `subscriber.Subscribe()` before `host.Start()`. Then:

```csharp
await dispatcher.Create("f1", new JObject { ["title"] = "SSO", ["riskLevel"] = "high" }); // -> plan (WaitingOnHuman)
await dispatcher.Dispatch("f1", new StateEvent("prd.approved", By: "user:pm"));            // the ONLY manual dispatch
// every subsequent event comes from a real activity completing through the subscriber.
// poll entity + log until state=="done" && >=4 hops (mirror DispatcherLifecycleTests' poll)
loaded!.State.Should().Be("done");
loaded.Status.Should().Be(EntityStatus.Completed);
hops.Should().ContainInOrder(
    "plan-prd.approved->build", "build-build.succeeded->test",
    "test-test.passed->deploy", "deploy-deploy.succeeded->done");
```

  Add a **failure test** in the same file: a tiny statechart fixture (`fixtures/failing.statechart.json`: `start --go--> working{activity: fail-wf}`, no `activity.failed` edge) + a `fail-wf.json` whose one step throws (a test step body with `ErrorBehavior=Terminate`); drive `start --go-> working`, and assert the entity ends `EntityStatus.Failed` (the subscriber saw `WorkflowTerminated` → `DispatchFailure` → Task 4 marks Failed), never left stuck `InProgress`.
- [ ] **Step 2: Run it, verify it fails** (`--filter FeatureOnRealActivities`): the lifecycle stalls at `build` (no dispatcher/subscriber yet).
- [ ] **Step 3: Implement** `ActivityOutcomeDispatcher` and `ActivityLifecycleSubscriber` as above.
- [ ] **Step 4: Run both green,** then the whole durable suite green.
- [ ] **Step 5: Commit** (`feat(statecharts): activity lifecycle subscriber — epoch-armed outcomes + failure detection`).

### Task 6: `ActivitySweep` (the source of truth)

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/ActivitySweep.cs`
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/ActivitySweepRecoveryTests.cs`

**Interfaces:**
- Consumes: `IPersistenceProvider.GetWorkflowInstances(WorkflowStatus?, string, DateTime?, DateTime?, int, int)` (the spike's A3 query — `[Obsolete]` but functional; suppress CS0612 locally), `IServiceScopeFactory` + `IEntityStore.Load` (fresh scope per call — `EfEntityStore` is Scoped), `ActivityOutcomeDispatcher` (Task 5), `ActivityConventions` (Task 3).
- Produces: `ActivitySweep` with `Task SweepOnce()` (tests call it directly) and a periodic background loop (a `Timer`/loop on a configurable interval — production; NOT leader-elected, deferred). Registered singleton; the loop started at host setup.

```csharp
public async Task SweepOnce()
{
    await ReconcileTerminal(WorkflowStatus.Complete);
    await ReconcileTerminal(WorkflowStatus.Terminated);
}

private async Task ReconcileTerminal(WorkflowStatus status)
{
    var instances = await _persistence.GetWorkflowInstances(status, null, null, null, 0, 1000);
    foreach (var inst in instances)
    {
        if (!ActivityConventions.TryParseReference(inst.Reference, out var entityId, out var epoch)) continue; // skip non-activity
        using var scope = _scopeFactory.CreateScope();
        var entity = scope.ServiceProvider.GetRequiredService<IEntityStore>().Load(entityId);
        if (entity is null || entity.Seq != epoch) continue;   // already dispatched / superseded (idempotency)
        if (status == WorkflowStatus.Complete) await _outcomes.DispatchCompletion(inst.Id, entityId, epoch);
        else await _outcomes.DispatchFailure(entityId, epoch);
    }
}
```

**Follow-up noted (not built here):** `GetWorkflowInstances(status, ...)` returns ALL terminal instances (capped 1000) and filters activities in code; over a long-lived cluster this wants a `createdFrom` time-window or purge-on-dispatch. Fine for Slice A; record it for the service phase.

- [ ] **Step 1: Write the failing sweep-recovery test.** Run `build-wf` for a seeded entity through the launcher with the subscriber deliberately NOT wired (models "the completing pod dropped it"); poll persistence until the `build-wf` instance is `Complete`; assert the entity has NOT advanced (still in `build`, still at launch epoch). Then call `sweep.SweepOnce()` and assert the entity advanced exactly once (moved out of `build`, one new log hop):

```csharp
await launcher.Launch("build-wf", buildEntity);          // no subscriber running
await PollForInstance(persistence, r => r.WorkflowDefinitionId == "build-wf" && r.Status == WorkflowStatus.Complete, 15s);
Load("f1").State.Should().Be("build");                    // dropped: nothing dispatched it
await sweep.SweepOnce();
// entity advanced once via the epoch-armed dispatch through the lock+gate
var after = await PollUntil(() => Load("f1").State != "build", 15s);
after.Seq.Should().Be(buildEntity.Seq + 1);
```

- [ ] **Step 2: Run it, verify it fails** (`SweepOnce` missing).
- [ ] **Step 3: Implement** `ActivitySweep` as above (the periodic loop can be a simple `while (!ct) { await SweepOnce(); await Task.Delay(interval, ct); }` started by a `Start()` method; tests exercise `SweepOnce()` directly).
- [ ] **Step 4: Run it green,** then the durable suite green.
- [ ] **Step 5: Commit** (`feat(statecharts): periodic activity sweep — the durable source of truth`).

### Task 7: The scale teeth — multi-host + idempotency

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/ActivitySpineMultiHostTests.cs`
- Reference: `DispatcherLifecycleTests.BuildHost` (build it TWICE against one connection string).

**Interfaces:**
- Consumes: everything from Tasks 3-6; two `IWorkflowHost`s sharing one Postgres database (one `TestDb.NewIsolatedConnectionString`, two `BuildHost` providers, both registering the activities + subscriber, both `host.Start()`).
- Produces: none (the scale proof the spec's "done" bar requires).

**Behavior to assert (observable):**
- [ ] **Step 1: Multi-host lifecycle — applied exactly once.** Two hosts on one database, both wired with `WorkflowActivityLauncher` + subscriber. Drive the feature lifecycle (`Create` + one `Dispatch("prd.approved")`) via host #1's dispatcher; workflow-core distributes the activity instances across both hosts, so some complete on host #2 and its subscriber dispatches. Poll to `done`; assert `Status == Completed` AND the log has exactly the four hops in order with NO duplicated hop (the epoch-armed dispatch through the distributed lock applied each outcome once, even though two subscribers were live).
- [ ] **Step 2: Idempotency under double-dispatch.** Seed an entity in `build` at `Seq=N`; run `build-wf` to `Complete`; then invoke BOTH paths for the same completion — call `outcomes.DispatchCompletion(instanceId, "f1", N)` directly AND `sweep.SweepOnce()`. Assert the entity advanced exactly ONCE (`Seq == N+1`, a single `build-build.succeeded->test` log hop) — the first wins, the epoch gate drops the second as stale.
- [ ] **Step 3: Run the whole durable suite green** (`dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests -maxcpucount:1`) — the multi-host tests spin up two hosts, so watch for the flake guidance; the flag is mandatory.
- [ ] **Step 4: Delete the retained spike** now that Tasks 5-6 no longer need it as reference: `git rm engine/tests/Shokunin.Statecharts.Durable.Tests/spikes/ActivityCompletionDetectionSpikeTests.cs`.
- [ ] **Step 5: Commit** (`test(statecharts): multi-host + idempotency proof; drop completion-detection spike`).

---

## Self-review

**Spec coverage (Slice A section by section):**
- "`WorkflowActivityLauncher`, slots into the existing `EnterStateStep` seam, stamps the launch epoch" → Task 3.
- "The activity input/seed contract (entityId, data, launch epoch)" → Task 3 (seed `{entityId, data}` + reference `activity:{entityId}:{launchEpoch}`).
- "The completion mechanism — fast path (per-host subscriber) over source of truth (periodic sweep)" → Task 5 (subscriber + shared `ActivityOutcomeDispatcher`) and Task 6 (sweep).
- "Epoch-armed outcomes — the idempotency linchpin, through the per-entity distributed lock + epoch gate" → Task 5 (`DispatchCompletion` arms with launch epoch) proven in Task 7 Step 2; the lock+gate already live in `StatechartDispatcher.Dispatch`.
- "The minimal `Failed` path (dead activity → entity `Failed`)" → Task 4 (`ApplyTransitionStep` reserved-event mark) + Task 5 (subscriber/`DispatchFailure` route).
- "feature's activities as real definitions, driven by a durable multi-host lifecycle test" → Task 2 (definitions, done) + Task 5 (single-host lifecycle) + Task 7 (multi-host).
- Slice A tests — feature single-host baseline (T5), multi-host (T7 S1), sweep recovery (T6), idempotency under double-dispatch (T7 S2), failure detection (T5) → all present.
- "throwaway spike settles completion-detection on real Postgres before the rest" → Task 1 (done); the probe is retained as reference and deleted in Task 7 Step 4.
- Deferred, confirmed absent from the plan: leader-elected sweep (noted in Phase 2 intro + Task 6), Slice B / bonsai, HTTP intake, `TimedOut`, failure-routing-as-data.

**Placeholder scan:** every task carries real code and concrete, observable assertions. The one deliberate deferral (the sweep's time-window/purge for a long-lived cluster) is explicitly labeled a service-phase follow-up with the reason, not a TBD in the build path.

**Type consistency (verified against source read during planning):** `IActivityLauncher.Launch(string, EntityInstance)` (EnterStateStep.cs:59); `IWorkflowHost.StartWorkflow(string, object, reference:)` (EnterStateStep.cs:101); `IStatechartDispatcher.Dispatch(string, StateEvent)` and the armed-event epoch gate (StatechartDispatcher.cs:112,142); `StateEvent(Type, Payload?, By?, ArmedSeq?)` (StateEvent.cs:14); `store.SaveWithLog(entity, TransitionRecord(...))` and the `if (transition is null)` block (ApplyTransitionStep.cs:79,126); `ILifeCycleEventHub.Subscribe(Action<LifeCycleEvent>)`, `WorkflowCompleted`/`WorkflowTerminated`, `GetWorkflowInstance`/`GetWorkflowInstances` (spike, verified). `ActivityConventions.BuildReference`/`TryParseReference`/`FailedEvent` are defined in Task 3 and consumed consistently in Tasks 4-6. Activity ids `build-wf`/`test-wf`/`deploy-wf` match `feature.statechart.json`. `launchEpoch == entity.Seq` at `Launch` time == the entry epoch (ApplyTransitionStep.cs:130 sets `PostWriteSeq`, which EnterStateStep hands the launcher via the freshly-loaded entity).

## Execution note

Phase 1 (Tasks 1-2) is complete. Execute Phase 2 in order: Task 3 (launcher) → Task 4 (Failed mark) → Task 5 (subscriber, depends on 3+4) → Task 6 (sweep, depends on 5's `ActivityOutcomeDispatcher`) → Task 7 (multi-host, depends on 5+6). Every task ends green on the full durable suite (`-maxcpucount:1`), since Tasks 4-6 touch production runtime.
