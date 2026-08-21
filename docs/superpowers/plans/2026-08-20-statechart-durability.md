# Statechart Durability + Escalation Timer Implementation Plan (Plan 2)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Turn Plan 1's in-process `StatechartRuntime` into the ADR-0015 durable model — one event is one short-lived durable transition workflow on workflow-core over the Postgres store (Plan 1.5) — and add the escalation timer, so a feature entity walks its full lifecycle durably, survives a host restart mid-transition, and a deadline races a decision to a single deterministic winner.

**Architecture:** A durable transition workflow (apply-transition then enter-state, as ADR-0014-style composed steps) replaces the synchronous `Drain` loop: it loads the entity through a per-transition DI scope, resolves the transition (ADR-0017 guards), does ONE `seq`-fenced write plus the append-only log, then — as its own side-effecting pointer — launches the state's activity and arms the escalation timer, and dies. A minimal programmatic dispatcher starts one transition workflow per inbound event and holds the epoch gate (a late timeout event whose `armedSeq` no longer matches the entity `seq` is dropped). The engine stays domain-agnostic: it gains one leaf primitive (`publishEvent`) and ISO-8601 interval parsing; the escalation timer is a loader-authored `delay → publishEvent` workflow, not engine code that reads entities. Activities are test doubles here (real agent/API activities and HTTP intake are Plan 4); the per-entity fenced lock is Plan 3 (Plan 2 relies on the optimistic `seq` fence for correctness).

**Tech Stack:** .NET 10, workflow-core 3.14.0 (unmodified), `WorkflowCore.Persistence.PostgreSQL`/EF Core 8 (Plan 1.5 adapter), Newtonsoft JSON (`JObject` data), xUnit + FluentAssertions + Testcontainers.PostgreSql (durable tests) + EphemeralMongo (contract parity).

**Spec:** `docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md` (and ADR-0015 transition-as-short-workflow, ADR-0017 guards, ADR-0018 lean/serialized writes, ADR-0019 HITL + escalation timer).

## Global Constraints

- **Never fork workflow-core** (ADR-0002). The transition workflow, the escalation timer, and `publishEvent` are all composed from public workflow-core extension points (`StepBody`/`StepBodyAsync`, programmatically built `WorkflowDefinition`s, `IWorkflowHost.StartWorkflow`/`PublishEvent`). If a durable mechanic cannot be reached through the public API, that is a wall to surface and redesign around — never a fork.
- **The engine (`Shokunin.Workflows`) stays domain-agnostic.** Nothing named `entity`, `statechart`, `transition`, or `seq` may appear in it. `publishEvent` and the ISO-8601 change are generic primitives. The statechart-shaped code (transition workflow, dispatcher, escalation arming, epoch gate) lives in `engine/src/Shokunin.Statecharts`.
- **`IEntityStore.Save` is NON-mutating** (decision approved 2026-08-20): it must not change the passed `EntityInstance`. A transition does exactly ONE `seq`-fenced write. The shared `EntityStoreContractTests` gains a fact proving Save does not mutate its argument; all three implementations (in-memory, EF, Mongo) satisfy it.
- **The dispatcher resolves `IEntityStore` per-transition inside a DI scope.** `EfEntityStore` is registered `Scoped` (Plan 1.5) and the host runs `ValidateScopes`/`ValidateOnBuild`; a captured singleton `IEntityStore` runs on Mongo but throws on Postgres. Never capture it; open a scope per transition.
- **Behavior tests on real Postgres** (Testcontainers), asserting observable state — the persisted entity row, the transition log, published events, `WorkflowStatus` — never internal counters. The escalation race, the crash-recovery gate, and per-entity serialization are the safety-critical claims and are guarded by observable behavior (a green suite here has shipped fake-green before).
- **.NET 10**, SDK pinned **10.0.102** via `global.json`. Build/test with `dotnet test Shokunin.sln -maxcpucount:1` — the flag is mandatory (cross-project ephemeral-DB contention; CLAUDE.md).
- **Central package management**: versions in `Directory.Packages.props`; versionless `<PackageReference>`s.
- **Scope boundary:** activities are test doubles that publish a scripted outcome event (real activities = Plan 4); the dispatcher is a minimal programmatic seam (HTTP intake = Plan 4); no per-entity fenced lock (Plan 3). Do not build ahead into those.
- Docs: US English, no hard word-wrap (one line per paragraph).

---

### Task 1: Make `IEntityStore.Save` non-mutating + single-write transition (touches shipped Plan-1 code)

The durable transition writes through `EfEntityStore`, which does not mutate its argument; Plan 1's `StatechartRuntime` leans on `InMemoryEntityStore.Save` mutating `entity.Seq` (it saves the same object twice per transition — once in `Drain`, once in `EnterState`). Align the contract to the production stores (non-mutating), and restructure the in-process runtime to a single `seq`-fenced write per transition so the in-memory and durable paths agree. This is the carry-forward from Plan 1.5's final review; it must keep Plan 1's suites green under the new contract.

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs` (Save must not mutate the arg)
- Modify: `engine/src/Shokunin.Statecharts/Runtime/StatechartRuntime.cs` (single write per transition: determine target status before the one Save; launch activity after, no second entity write)
- Modify: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs` (add the non-mutation fact)
- Test: existing `engine/tests/Shokunin.Statecharts.Tests/StatechartRuntimeTests.cs`, `FeatureLifecycleTests.cs`, `InMemoryEntityStoreTests.cs`, and the Postgres/Mongo `EntityStore` contract subclasses are the regression guard — all must stay green.

**Interfaces:**
- Unchanged signature `void Save(EntityInstance entity)` — the *contract* narrows: on success the STORE advances to `stored.Seq+1`; the passed `entity`'s `Seq` is left untouched.
- Produces (contract test): `Save_does_not_mutate_the_passed_entity` asserting `entity.Seq` is unchanged after Save while `Load(id).Seq` advanced.

- [ ] **Step 1: Add the failing non-mutation contract fact**

Add to `EntityStoreContractTests` (runs against in-memory here, and against EF/Postgres + Mongo via the existing subclasses):

```csharp
[Fact]
public void Save_does_not_mutate_the_passed_entity()
{
    var s = NewStore();
    s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
    var e = s.Load("e1")!;
    e.State = "b";
    s.Save(e);
    e.Seq.Should().Be(0);              // the caller's copy is NOT advanced by Save
    s.Load("e1")!.Seq.Should().Be(1);  // the store advanced
}
```

- [ ] **Step 2: Run it — the in-memory store fails (it mutates today)**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~EntityStoreContractTests"`
Expected: FAIL on the in-memory subclass (`e.Seq` is `1`, not `0`); PASS on EF/Postgres + Mongo (already non-mutating), confirming the fact matches the production stores.

- [ ] **Step 3: Make `InMemoryEntityStore.Save` non-mutating**

Replace the in-place bump with a bumped clone, leaving the argument untouched:

```csharp
public void Save(EntityInstance entity)
{
    if (!_entities.TryGetValue(entity.Id, out var stored))
        throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
    if (stored.Seq != entity.Seq)
        throw new ConcurrencyException($"Stale write to '{entity.Id}': expected seq {stored.Seq}, got {entity.Seq}.");
    var toStore = Clone(entity);   // Clone already deep-copies Data (models a real store)
    toStore.Seq = entity.Seq + 1;
    _entities[entity.Id] = toStore;
}
```

- [ ] **Step 4: Restructure `StatechartRuntime` to one write per transition**

The runtime currently writes twice per transition (transition apply, then enter-state status) on the same mutated object. With a non-mutating Save the second write would carry a stale `seq`. Fold the status decision into the single write, and launch the activity AFTER the write with no second entity write. In `Drain`, replace the `Save` + `EnterState`-that-saves pair with:

```csharp
var target = _def.States[transition.To];
var status = target.Terminal ? EntityStatus.Completed
           : target.Activity is null ? EntityStatus.WaitingOnHuman
           : EntityStatus.InProgress;

entity.Data = merged;
entity.State = transition.To;
entity.Status = status;
if (target.Terminal) entity.ClosedAt = _clock();
_store.Save(entity);                                   // the SINGLE seq-fenced write
_store.AppendLog(new TransitionRecord(entityId, entity.Seq, from, evt.Type, transition.When, transition.To, evt.By, _clock()));

// launch the activity AFTER the write (no entity write); its emitted events chain via the queue
if (target.Activity is not null)
    foreach (var emitted in _activities.Invoke(target.Activity, entity))
        queue.Enqueue(emitted);
```

Apply the same single-write shape to `Create` (compute the initial state's status before the one initial Save; launch the initial activity after). Delete the now-unused `EnterState` double-save path. Note: the log's `Seq` is the pre-advance `entity.Seq` (matching Plan 1's recorded behavior — the log records the seq the write was fenced at).

- [ ] **Step 5: Run the full statechart + contract suites — all green under the new contract**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~Shokunin.Statecharts.Tests|FullyQualifiedName~EntityStoreContractTests"`
Expected: PASS — `FeatureLifecycleTests` (full plan→build→test→deploy→done including the `build.failed` loop and the guarded high→test hop) and `StatechartRuntimeTests` still green with one write per transition; the non-mutation fact green on all three stores. If a feature-lifecycle hop regressed, the status-before-write mapping is wrong — fix the mapping, not the test.

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs engine/src/Shokunin.Statecharts/Runtime/StatechartRuntime.cs engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs
git commit -m "refactor(statecharts): IEntityStore.Save non-mutating + single seq-fenced write per transition"
```

---

### Task 2: ISO-8601 interval parsing (`PT2H`) in `IntervalBinding`

The spec authors deadlines as ISO-8601 durations (`deadline: { after: "PT2H" }`), but `IntervalBinding` parses only .NET `TimeSpan` format (`TimeSpan.TryParse` rejects `"PT2H"`). Add an `XmlConvert.ToTimeSpan` fallback so both forms work, preserving the negative/terminate guards.

**Files:**
- Modify: `engine/src/Shokunin.Workflows/Loading/IntervalBinding.cs` (both the literal branch in `AddInterval` and the runtime `ToTimeSpan`)
- Test: `engine/tests/Shokunin.Workflows.Tests/IntervalBindingTests.cs` (add ISO-8601 cases)

**Interfaces:**
- No signature change. A new internal helper `TryParseInterval(string raw, out TimeSpan span)` that tries `TimeSpan.TryParse` then `XmlConvert.ToTimeSpan`, used by both call sites.

- [ ] **Step 1: Write failing tests for ISO-8601 literal + runtime paths**

Add to `IntervalBindingTests` (mirror the existing `"00:00:30"` / `"-00:05:00"` / `"not-a-duration"` cases):

```csharp
[Fact]
public void Iso8601_literal_PT2H_parses_to_two_hours()
{
    // Build a Delay step through the loader with delay:"PT2H"; assert the bound Period is 2h.
    // (mirror the existing literal-interval test's loader-build + input inspection)
}

[Fact]
public void Iso8601_runtime_path_resolving_to_PT30M_parses()
{
    // A binder path resolving to "PT30M" coerces to 30 minutes via ToTimeSpan.
}
```

- [ ] **Step 2: Run — verify FAIL** (`"PT2H"` currently unparseable). Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~IntervalBindingTests"` → FAIL.

- [ ] **Step 3: Add the ISO-8601 fallback**

```csharp
// Tries .NET TimeSpan format first, then ISO-8601 duration (XmlConvert). Keeps the existing
// TimeSpan literals working; adds "PT2H"/"PT30M"/"P1DT2H" support the spec's deadlines use.
private static bool TryParseInterval(string raw, out TimeSpan span)
{
    if (TimeSpan.TryParse(raw, out span)) return true;
    try { span = System.Xml.XmlConvert.ToTimeSpan(raw); return true; }
    catch (FormatException) { span = default; return false; }
}
```

In `ToTimeSpan` (runtime), replace `TimeSpan.TryParse(raw, out var span)` with `TryParseInterval(raw, out var span)` (keep the null check above it and the negative check below it — `XmlConvert.ToTimeSpan("-PT5M")` yields a negative `TimeSpan`, which the existing `span < TimeSpan.Zero` guard already rejects → Terminate). In `AddInterval` (literal branch), replace `TimeSpan.TryParse(rawValue, out var literal)` with `TryParseInterval(rawValue, out var literal)` (the load-time negative check still applies).

- [ ] **Step 4: Run — verify PASS** (both ISO-8601 and TimeSpan forms, negative still terminates). Run the filter → PASS.

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Workflows/Loading/IntervalBinding.cs engine/tests/Shokunin.Workflows.Tests/IntervalBindingTests.cs
git commit -m "feat(engine): ISO-8601 duration support in IntervalBinding (PT2H) alongside TimeSpan format"
```

---

### Task 3: `PublishEventStep` + the `publishEvent` leaf loader shape (engine, domain-agnostic)

The escalation timer (Task 7) and any activity completion need a generic, authorable "emit a workflow-core event" step. Add a `PublishEventStep` (a `StepBodyAsync` that awaits `host.PublishEvent`) and a `publishEvent` leaf shape mirroring `waitFor` (event name constant, key literal-or-path via `EventKeyBinding`, payload from a path), so `delay → publishEvent` is expressible as a loader-built workflow.

**Files:**
- Create: `engine/src/Shokunin.Workflows/Steps/PublishEventStep.cs`
- Create: `engine/src/Shokunin.Workflows/Loading/Shapes/PublishEventStrategy.cs`
- Modify: `engine/src/Shokunin.Workflows/Loading/ShokuninDefinition.cs` (add the `PublishEventDefinition` + `publishEvent` marker on `StepDefinition`, mirroring `WaitForDefinition`)
- Modify: `engine/src/Shokunin.Workflows/Loading/ShokuninDefinitionLoader.cs` (register `PublishEventStrategy` before `_schemaStrategy`, beside `_waitForStrategy`)
- Test: `engine/tests/Shokunin.Workflows.Tests/LoaderPublishEventTests.cs`

**Interfaces:**
- Produces: `public sealed class PublishEventStep : StepBodyAsync { public string EventName {get;set;} public string EventKey {get;set;} public string? PayloadPath {get;set;} }` in `Shokunin.Workflows.Steps`, constructor-injecting `IWorkflowHost`.
- Produces: JSON shape `{ "id":"emit", "stepType":"noop", "publishEvent": { "event":"deploy.timed-out", "key":"$.entityId", "payload":"$.timeoutPayload" }, "next":"..." }`; `PublishEventDefinition { string Event; string Key; string? Payload; }`.
- Consumes: `EventKeyBinding.AddEventKey` (kata), `StepInputs.AddConstantObjectInput`, the leaf continuation shape from `WaitForStrategy`/`DelayStrategy`.

- [ ] **Step 1: Write the failing test — a loader-built `delay(short) → publishEvent` workflow emits the event, resumed by a parked `waitFor`**

Model on `LoaderWaitForTests` (in-memory host). One workflow parks on `waitFor` for `emitted.evt` keyed `k1`; a second single-step `publishEvent` workflow (or the same workflow's second step) emits it; assert the waiter resumes with the payload. This proves `PublishEventStep` actually calls `host.PublishEvent` with the bound name/key/payload.

```csharp
[Fact]
public async Task PublishEvent_step_emits_the_event_that_resumes_a_parked_waitFor()
{
    // waiter: { waitFor:{event:"e1", key:"k1"}, outputPath:"$.got" }
    // emitter: { publishEvent:{ event:"e1", key:"k1", payload:"$.body" } }, Data seeded { body:{ok:true} }
    // start waiter, start emitter, assert waiter completes with $.got.ok == true
}
```

- [ ] **Step 2: Run — verify FAIL** (`publishEvent` marker unrecognized). Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~LoaderPublishEventTests"` → FAIL.

- [ ] **Step 3: Implement `PublishEventStep`**

```csharp
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Shokunin.Workflows.Binding;   // if payload resolution needs the binder; else resolve at build
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace Shokunin.Workflows.Steps;

/// <summary>
/// A generic leaf that emits a workflow-core external event, then continues. Agent- and
/// domain-agnostic: it knows nothing of statecharts. Injects <see cref="IWorkflowHost"/> (DI-
/// constructed, exactly as the kata launcher does) and awaits <c>PublishEvent</c> so a parked
/// waiter (EventWaitStep) resumes. EventName is a constant; EventKey is bound literal-or-path by
/// the loader; PayloadPath (optional) selects the event payload out of this workflow's Data.
/// </summary>
public sealed class PublishEventStep : StepBodyAsync
{
    private readonly IWorkflowHost _host;
    public PublishEventStep(IWorkflowHost host) => _host = host;

    public string EventName { get; set; } = default!;
    public string EventKey { get; set; } = default!;
    public string? PayloadPath { get; set; }

    public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
    {
        var data = (JObject)ctx.Workflow.Data;
        JToken payload = string.IsNullOrEmpty(PayloadPath) ? new JObject() : (data.SelectToken(PayloadPath) ?? JValue.CreateNull());
        await _host.PublishEvent(EventName, EventKey, payload).ConfigureAwait(false);
        return ExecutionResult.Next();
    }
}
```

(Register `PublishEventStep` as a DI transient in any host that loads a `publishEvent` workflow — note this in the host-wiring task and the escalation-timer registration.)

- [ ] **Step 4: Add the `publishEvent` marker + `PublishEventDefinition`** to `ShokuninDefinition.cs` (mirror `WaitFor`/`WaitForDefinition`): `[JsonProperty("publishEvent")] public PublishEventDefinition? PublishEvent { get; set; }` and a class with `Event` (required), `Key` (required), `Payload?`.

- [ ] **Step 5: Add `PublishEventStrategy`** — mirror `WaitForStrategy.Build` exactly: `Handles(step) => step.PublishEvent is not null`; a leaf; build `WorkflowStep<PublishEventStep>` with `ErrorBehavior = Terminate`; wire `EventName` (constant), `EventKey` (via `EventKeyBinding.AddEventKey<PublishEventStep>`), `PayloadPath` (constant from `step.PublishEvent.Payload`); the null-matching `ValueOutcome → next` continuation; reject `outcomes`/`outcomeFrom`/`default`/`do` in `ValidatePublishEventShape`.

- [ ] **Step 6: Register the strategy** in `ShokuninDefinitionLoader`'s `_strategies` array immediately before `_schemaStrategy` (beside `_waitForStrategy`).

- [ ] **Step 7: Run — verify PASS.** Then a shape-validation test (a `publishEvent` with `do`/`outcomes` throws at `Load()`), mirroring `LoaderWaitForTests`. Run → PASS.

- [ ] **Step 8: Commit**

```bash
git add engine/src/Shokunin.Workflows/Steps/PublishEventStep.cs engine/src/Shokunin.Workflows/Loading/Shapes/PublishEventStrategy.cs engine/src/Shokunin.Workflows/Loading/ShokuninDefinition.cs engine/src/Shokunin.Workflows/Loading/ShokuninDefinitionLoader.cs engine/tests/Shokunin.Workflows.Tests/LoaderPublishEventTests.cs
git commit -m "feat(engine): generic publishEvent leaf shape on a StepBodyAsync host emit"
```

---

### Task 4: Prove the load-bearing durable mechanic — publish + start-a-workflow from WITHIN a running durable workflow on Postgres (front-loaded risk)

The transition workflow will, from inside its steps, `StartWorkflow` (the activity, the escalation timer) and the escalation timer will `PublishEvent` — all from within a running, persisted workflow instance on Postgres, and must survive a host restart. No existing code does this synchronously inside a step (the kata published from a background `Task`, not inside `Run`). Prove it composes before building the transition on top of it. If it does not, the fallback is Task 5's note: the dispatcher orchestrates `StartWorkflow`/`PublishEvent` OUTSIDE the workflow steps, driven by the transition workflow's completion.

**Files:**
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/HostReentrancyOnPostgresTests.cs`

**Interfaces:**
- Consumes: `PostgresFixture` (Plan 1.5), `AddPostgresPersistence`, `PublishEventStep` (Task 3), `EventWaitStep`, the loader, `host.StartWorkflow`.

- [ ] **Step 1: Write the failing/uncertain test — a "parent" durable workflow starts a "child" and the child publishes an event that resumes a waiter, across a host restart**

A parent workflow whose first step (a small `StepBodyAsync` injecting `IWorkflowHost`) calls `host.StartWorkflow("child", childData)` and completes; the child is a loader `publishEvent` workflow that emits `child.done` keyed `k`; a separate waiter parks on `waitFor` `child.done`/`k`. Start the waiter + the parent on host 1, `host.Stop()`, bring host 2 up on the same Postgres connection, and assert the waiter reaches `Complete` with the child's payload. This exercises start-from-step + publish-from-step + durability together.

```csharp
[Fact]
public async Task Start_and_publish_from_within_a_durable_workflow_compose_and_survive_restart_on_postgres()
{
    // parent step: await host.StartWorkflow("emit-child", new JObject{["body"]={ok:true}});  return Next()
    // emit-child: { publishEvent:{ event:"child.done", key:"kx", payload:"$.body" } }
    // waiter: { waitFor:{ event:"child.done", key:"kx" }, outputPath:"$.got" }
    // host1: register all three; start waiter + parent; Stop.
    // host2 (same conn): PublishEvent is NOT called by the test -- the child does it; assert waiter Complete, $.got.ok true.
}
```

- [ ] **Step 2: Run it on Postgres.** Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~HostReentrancyOnPostgresTests"`
  - Expected PASS (start/publish from a step are host API calls, not reentrant locks). **If it hangs or errors**, that is the wall: STOP, record exactly how it fails, and switch Task 5's design to dispatcher-orchestrated `StartWorkflow`/`PublishEvent` (the transition workflow only writes; the dispatcher reacts to its completion). Do not fork.

- [ ] **Step 3: Commit** the proving test (it stays as a regression guard for the mechanic).

```bash
git add engine/tests/Shokunin.Persistence.Postgres.Tests/HostReentrancyOnPostgresTests.cs
git commit -m "test(engine): prove start+publish from within a durable workflow compose on Postgres"
```

---

### Task 5: The durable transition workflow (apply-transition + enter-state) on the Postgres store

The heart of Plan 2: replace the synchronous `Drain` with a short durable workflow-core workflow that applies ONE transition and dies. Two composed steps (ADR-0014 split-step): `ApplyTransitionStep` (load through a scope, resolve the guarded transition, ONE `seq`-fenced write + append log) and `EnterStateStep` (the side-effecting pointer: launch the target state's activity and, if the target has a deadline, arm the escalation timer). Crash between the write and the launch must recover without double-applying (ADR-0015's headline gate — proven in Task 8).

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/StateEventInput.cs` (the transition workflow's `Data` shape: `entityId`, `type`, `payload?`, `by?`, `armedSeq?`)
- Create: `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs`
- Create: `engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs`
- Create: `engine/src/Shokunin.Statecharts/Durable/TransitionWorkflow.cs` (programmatic `WorkflowDefinition`/`IWorkflow<JObject>`: `ApplyTransition → EnterState`)
- Create: `engine/src/Shokunin.Statecharts/Durable/IActivityLauncher.cs` (the durable activity seam — `Launch(activityId, EntityInstance)`; a test double publishes a scripted outcome, real launchers are Plan 4)
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/DurableTransitionTests.cs`

**Interfaces:**
- Consumes: `IEntityStore` (resolved per-transition in a scope — see Task 6 dispatcher; the steps take it via `IServiceScopeFactory` or an injected scoped resolver), `TransitionResolver`, `DataSchemaValidator`, `StatechartDefinition`, `IActivityLauncher`, `IWorkflowHost` (to arm the escalation timer via `StartWorkflow`).
- Produces: `ApplyTransitionStep` does exactly the Task-1 single-write logic (load → merge payload → resolve → validate → status-before-write → ONE `Save` → `AppendLog`), writing the resolved target + `armedSeq = new seq` into the workflow `Data` for `EnterStateStep`. `EnterStateStep` launches the activity (`IActivityLauncher.Launch`) and, if the target state has a `deadline`, calls `host.StartWorkflow("escalation-timer", …)` (Task 7). The `seq` fence makes `ApplyTransition` safe to re-run: on recovery it reloads and, if the write already landed (entity already in the target state at the advanced seq), re-resolving the same event no-ops (guard/again — assert in Task 8).
- **Epoch gate lives in the dispatcher, NOT here (single home — see Task 6).** `ApplyTransitionStep` does NOT re-check `armedSeq`; its `seq` fence (the one `Save`) is the concurrency backstop — if the entity moved between the dispatcher's gate check and this write, the fenced `Save` throws `ConcurrencyException` (Task 10). Do not duplicate the epoch check here.
- **Test-project placement:** the durable statechart tests are STATECHART tests that happen to need Postgres — they do NOT belong in the persistence adapter's `Shokunin.Persistence.Postgres.Tests` (that project tests the EF adapter). Create/use a statechart-owned Postgres-backed test project (`engine/tests/Shokunin.Statecharts.Durable.Tests`, referencing `Shokunin.Statecharts` + `AddPostgresPersistence` + a Postgres Testcontainers fixture — reuse the `PostgresFixture` pattern). All the `Shokunin.Persistence.Postgres.Tests/...` test paths in Tasks 4–10 read as this statechart-durable test project.

- [ ] **Step 1: Write the failing SINGLE-transition durable test on Postgres**

Prove ONE durable transition in isolation (the full-lifecycle chaining is Task 6, once the dispatcher exists). Seed an entity directly in the Postgres store in a human-gated state (`plan`), then start ONE transition-workflow instance directly via `host.StartWorkflow(TransitionWorkflow.Id, seededEvent)` for `prd.approved`, and poll the persisted row: it advances to `state=build`/`seq+1`, the log records `plan-prd.approved->build`, and the target `build` activity is launched exactly once (observed via the test `IActivityLauncher`'s published outcome, not an internal counter). No dispatcher yet — a bare `host.StartWorkflow` drives the one transition.

```csharp
[Fact]
public async Task One_durable_transition_applies_writes_and_launches_the_activity_on_postgres()
{
    // AddPostgresPersistence + engine singletons + register TransitionWorkflow + a scripted IActivityLauncher.
    // store.Create(f1 {state:"plan", status:WaitingOnHuman, riskLevel:high, seq:0}); (or via a Create call)
    // host.StartWorkflow(TransitionWorkflow.Id, StateEventInput{entityId:"f1", type:"prd.approved", by:"user:pm"}).
    // poll store.Load("f1") until state=="build"; assert seq==1, log has plan-prd.approved->build, By==user:pm,
    //   and the build activity was launched once (its scripted outcome observed).
}
```

- [ ] **Step 2: Run — verify FAIL** (types missing). → FAIL.

- [ ] **Step 3: Implement `StateEventInput`, `ApplyTransitionStep`, `EnterStateStep`, `TransitionWorkflow`, and a test `IActivityLauncher`.** Reuse the Task-1 single-write logic verbatim in `ApplyTransitionStep`. `EnterStateStep` is the side-effecting pointer (its own step so recovery re-runs only it, not the write). Resolve `IEntityStore` inside the steps through a DI scope (`IServiceScopeFactory`, never a captured singleton).

- [ ] **Step 4: Run — verify PASS** (one durable transition applied + activity launched, persisted). The multi-hop chaining (activity completion → next transition) is Task 6's dispatcher; here a single transition is driven directly.

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Durable/ engine/tests/Shokunin.Persistence.Postgres.Tests/DurableTransitionTests.cs
git commit -m "feat(statecharts): durable transition workflow (apply-transition + enter-state) on Postgres"
```

---

### Task 6: The minimal dispatcher — one transition per event, scope-per-transition, the epoch gate

The programmatic seam that turns an inbound event into a transition-workflow instance (the thing Plan 4's HTTP intake will sit behind). It opens a DI scope per transition (so `EfEntityStore` resolves correctly), starts the transition workflow, and holds the epoch gate for late escalation-timer events.

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/IStatechartDispatcher.cs` (`Task Dispatch(StateEvent evt)`; `Task<string> Create(string id, JObject data)`)
- Create: `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs`
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/DispatcherEpochTests.cs`

**Interfaces:**
- Consumes: `IWorkflowHost` (start the transition workflow), `IServiceScopeFactory` (scope per transition), the `StatechartDefinition`.
- Produces: `Dispatch(evt)` starts one `TransitionWorkflow` instance seeded with the event; activity launchers and the escalation timer publish their outcomes back to `Dispatch` (in Plan 2 via a programmatic sink; Plan 4 makes it HTTP intake). The **epoch gate** lives here (single home): a `StateEvent` carrying `armedSeq` is loaded-and-checked in a scope; if the entity's current `seq != armedSeq`, `Dispatch` drops it (no transition started). `ApplyTransitionStep` does NOT re-check (its `seq` fence is the backstop).

- [ ] **Step 1: Write the failing durable FULL-LIFECYCLE test on Postgres** (the chaining the dispatcher enables — moved here from Task 5 because it needs the dispatcher to route activity completions)

Model on Plan 1's `FeatureLifecycleTests` but durable and dispatcher-driven: load `feature.statechart.json`, register the `TransitionWorkflow` + a scripted `IActivityLauncher` test double whose completions publish the next event back to `Dispatch` (build fails once then succeeds; test passes; deploy succeeds). `dispatcher.Create("f1", {title, riskLevel:high})`; it parks in `plan` (human-gated); `dispatcher.Dispatch(prd.approved)`; poll the persisted row to `state=done`/`status=completed`, asserting the transition log's full hop sequence (`plan-prd.approved->build`, the `build.failed` self-loop, `build.succeeded->test` via the high-risk guard, `test.passed->deploy`, `deploy.succeeded->done`).

```csharp
[Fact]
public async Task High_risk_feature_walks_full_lifecycle_durably_via_the_dispatcher_on_postgres()
{
    // dispatcher over AddPostgresPersistence + TransitionWorkflow + scripted IActivityLauncher
    //   (each activity completion => dispatcher.Dispatch(nextEvent)).
    // dispatcher.Create("f1", {title, riskLevel:"high"}); dispatcher.Dispatch(new StateEvent("f1","prd.approved", by:"user:pm"));
    // poll store.Load("f1") until state=="done"; assert Status==Completed and the log hop sequence in order.
}
```

- [ ] **Step 2: Write the failing epoch-gate test** — an entity in state `deploy` at `seq=N` receives a stale timeout event `{type:"deploy.timed-out", armedSeq:N-1}`; assert `Dispatch` drops it (no state change, no log entry, no transition instance started). Then a same-epoch timeout `{armedSeq:N}` transitions.

- [ ] **Step 3: Implement `StatechartDispatcher`** — `Create` (initial transition) and `Dispatch` (per event); scope-per-call for the entity load; `host.StartWorkflow(TransitionWorkflow.Id, seededData)`; the epoch check (load current `seq` in a scope, drop on mismatch) before starting. Run both tests → PASS: the full lifecycle chains to `done`, and the stale timeout no-ops.

- [ ] **Step 4: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Durable/IStatechartDispatcher.cs engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs engine/tests/Shokunin.Persistence.Postgres.Tests/DispatcherEpochTests.cs
git commit -m "feat(statecharts): minimal dispatcher — transition per event, scope-per-transition, epoch gate"
```

---

### Task 7: The escalation timer — `delay → publishEvent` armed on deadline entry + the escalation race

A state with a `deadline: { after, emit }` arms a durable escalation-timer workflow on entry: a loader-built `delay(after) → publishEvent(emit, key=entityId, payload={armedSeq})`. On fire it publishes the timeout event carrying the armed `seq`; the dispatcher's epoch gate (Task 6) makes a late timer a no-op if the entity already moved on. This is the one net-new capability composed entirely from `delay` (ADR-0012) + `publishEvent` (Task 3) + the epoch gate — no engine code reads an entity.

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Durable/EscalationTimerWorkflow.cs` (or an embedded `escalation-timer.json` loaded by the runtime) — `delay(after) → publishEvent(emit, key:"$.entityId", payload:"$.timeoutPayload")`
- Modify: `engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs` (arm it when the target state has a `deadline`, seeding `{after, emit, entityId, timeoutPayload:{type:emit, armedSeq}}`)
- Modify: `engine/src/Shokunin.Statecharts/Definition/StateDefinition.cs` + a `DeadlineDefinition { after, emit }` if not already present (ADR-0019 shape)
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/EscalationRaceTests.cs`

**Interfaces:**
- Consumes: `delay` + `publishEvent` shapes, `IWorkflowHost.StartWorkflow`, the epoch gate (Task 6).
- Produces: `deadline` on a `StateDefinition`; on entry `EnterStateStep` starts the escalation-timer workflow with `after` and a payload stamping `armedSeq = entity.Seq` (the entry epoch).

- [ ] **Step 1: Write the failing escalation-race tests (the deadline-honest gate)** on Postgres — two cases against `feature.statechart.json`'s `deploy` state (`deadline: { after:"PT2H", emit:"deploy.timed-out" }`, but use a SHORT `after` like `"00:00:02"` in the test fixture so it fires fast):
  1. **Decision wins:** a `deploy.succeeded` arrives before the deadline → entity reaches `done`; the later-firing timer's `deploy.timed-out` is a no-op (epoch mismatch) — assert a single transition, no double-apply.
  2. **Timer wins:** no decision → the timer fires `deploy.timed-out` → entity routes to `build`; assert exactly one timeout transition.

```csharp
[Theory]
[InlineData(/* decisionBeforeDeadline */ true,  "done")]
[InlineData(/* decisionBeforeDeadline */ false, "build")]
public async Task Deadline_races_decision_to_a_single_winner(bool decisionFirst, string expectedState) { ... }
```

- [ ] **Step 2: Run — verify FAIL.** → FAIL.

- [ ] **Step 3: Implement the escalation-timer workflow + arming in `EnterStateStep`** (short `after` bound from the definition; `armedSeq` stamped from the entry `seq`). Run — verify PASS: a single deterministic winner in both cases, asserted on the persisted row + log.

- [ ] **Step 4: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Durable/EscalationTimerWorkflow.cs engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs engine/src/Shokunin.Statecharts/Definition/StateDefinition.cs engine/tests/Shokunin.Persistence.Postgres.Tests/EscalationRaceTests.cs
git commit -m "feat(statecharts): escalation timer (delay->publishEvent) + deadline-races-decision single-winner"
```

---

### Task 8: Crash-recovery gate — transition survives a host restart without double-applying (ADR-0015 headline)

The ADR-0015 gate: a transition workflow that crashes between writing the new state and launching its activity recovers without double-applying the transition or dropping the activity. Prove it with a genuine two-host restart on Postgres, exploiting the split-step (`ApplyTransition` completes as its own pointer; `EnterState` is the side-effecting pointer).

**Files:**
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/TransitionCrashRecoveryTests.cs`

- [ ] **Step 1: Write the failing/uncertain test** — start a transition on host 1 that writes the new state (ApplyTransition completes) then `host.Stop()` before EnterState launches; bring host 2 up on the same Postgres; assert the entity is in the target state exactly once (seq advanced by exactly one, one log entry) and the activity is launched exactly once on recovery (the test `IActivityLauncher` counts launches — asserted via the launched activity's observable effect, e.g. a single published outcome, NOT an internal counter).

- [ ] **Step 2: Run on Postgres.** Expected PASS (seq fence + split-step). If recovery double-applies (seq advanced twice, or two log entries), the split-step boundary is wrong — the write and the launch must be separate pointers; fix the workflow composition, record the finding. If the activity is dropped, EnterState is not re-run on recovery — it must be its own pointer.

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Persistence.Postgres.Tests/TransitionCrashRecoveryTests.cs
git commit -m "test(statecharts): transition crash-recovery — no double-apply across host restart (ADR-0015)"
```

---

### Task 9: HITL park + resume on Postgres

A human-gated state (no activity) sets `waiting-on-human` and waits for an external decision event through the dispatcher; on the decision it transitions and records the actor. Prove it durably (park in the store across a restart, resume on the decision event), mirroring the kata `waitFor` durability but at the entity level.

**Files:**
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/HitlResumeTests.cs`

- [ ] **Step 1: Write the failing test** — `feature.statechart.json`'s `plan` state is human-gated (no activity). Create an entity: assert it parks `state=plan`/`status=waiting-on-human` in Postgres; `host.Stop()`; host 2 up; dispatch `prd.approved` (By: `user:pm`); assert it transitions to `build` and the log's actor is `user:pm`.

- [ ] **Step 2: Run — verify PASS.** (No implementation expected beyond Tasks 5-6; this is a gate on the existing durable machinery. If the waiting entity doesn't resume, the dispatcher isn't routing the decision event to a fresh transition.)

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Persistence.Postgres.Tests/HitlResumeTests.cs
git commit -m "test(statecharts): HITL park waiting-on-human and resume on the decision event (Postgres)"
```

---

### Task 10: Per-entity serialization via the seq fence (lock is Plan 3)

Two events for one entity applied concurrently must serialize with no lost update and no torn read. Plan 2 relies on the optimistic `seq` fence (the fenced lock is Plan 3); prove the fence rejects the lost update — one of two concurrent transitions wins, the other retries or fails cleanly, and the entity ends in a single consistent state.

**Files:**
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/ConcurrentEventsSerializeTests.cs`

- [ ] **Step 1: Write the failing/uncertain test** — dispatch two valid events for one entity so their transitions race (both load at `seq=N`); assert exactly one write lands (`seq=N+1`, one log entry for the winner) and the loser's transition either retries onto the new state or ends without corrupting the row — never `seq=N+2` from two blind writes, never a torn state. Assert on the persisted row + log only.

- [ ] **Step 2: Run on Postgres.** Expected PASS via the `seq` fence (the `ConcurrencyException` path). Note in the test header: absent the Plan 3 lock, the loser surfaces `ConcurrencyException` rather than being transparently serialized — that is acceptable for Plan 2 (correctness holds; the lock buys throughput/transparency in Plan 3).

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Persistence.Postgres.Tests/ConcurrentEventsSerializeTests.cs
git commit -m "test(statecharts): concurrent events on one entity serialize via the seq fence (no lost update)"
```

---

### Task 11: Reconcile the record — ADR-0019 note, a new durable-transition ADR, spec/plan cleanup

Capture the settled decisions and the ADR-0019 refinement.

**Files:**
- Modify: `docs/adr/0019-hitl-parked-event-escalation-timer.md` (a dated note: the epoch gate lives in the dispatcher, not inside the timer — the timer emits `armedSeq`; the runtime drops a stale timeout; this keeps the engine domain-agnostic, `publishEvent` + `delay` compose it)
- Create: `docs/adr/0022-durable-transition-workflow-and-dispatcher.md` (the transition-as-short-durable-workflow shape, the split-step crash-safety, the minimal dispatcher + scope-per-transition, `IEntityStore.Save` non-mutating single-write, the escalation timer as `delay→publishEvent`; mirror ADR-0014's post-build format with real "Enforced by" test references)
- Modify: `docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md` only if the implementation diverged; leave the spec for Plans 3-4 (do NOT delete it — Plans 3/4 still argue from it)
- Delete: this plan file (scaffolding, once the work lands; the ADRs are the record) — the controller removes it at finish, not here

- [ ] **Step 1: Write the ADR-0019 note + ADR-0022** citing the real gates: `DurableTransitionTests` (full lifecycle), `EscalationRaceTests` (single winner), `TransitionCrashRecoveryTests` (no double-apply), `HitlResumeTests`, `ConcurrentEventsSerializeTests`, `DispatcherEpochTests`, and the `Save_does_not_mutate_the_passed_entity` contract fact.
- [ ] **Step 2: Skim the spec against what was built; fix any divergence inline (do not delete the spec).**
- [ ] **Step 3: Full solution green** (`dotnet test Shokunin.sln -maxcpucount:1`). Commit.

```bash
git add docs/adr/0019-hitl-parked-event-escalation-timer.md docs/adr/0022-durable-transition-workflow-and-dispatcher.md docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md
git commit -m "docs: ADR-0022 durable transition/dispatcher; ADR-0019 epoch-gate-in-dispatcher note"
```

- [ ] **Step 4: Finish the branch** — REQUIRED SUB-SKILL: Use superpowers:finishing-a-development-branch (verify tests, present integration options; the merge is the human's call).

---

## Self-Review

**Spec coverage (against `2026-08-20-statechart-bpm-runtime-design.md`):**
- Generic transition workflow (apply-transition + enter-state, ADR-0014 composed steps) → Task 5.
- Escalation-timer primitive (durable delay + epoch-gated conditional emit) → Tasks 3 (`publishEvent`) + 7 (arming) + 6 (epoch gate); ISO-8601 `after` → Task 2.
- Transition lifecycle (one event = one short workflow, activity completion is the next event) → Tasks 5-6.
- Guards first-match (ADR-0017) → reused from Plan 1 `TransitionResolver` (unchanged), exercised in Task 5.
- Lean row + append-only log + validate-on-write → Plan 1/1.5 (unchanged); single-write contract → Task 1.
- HITL park + deadline (ADR-0019) → Tasks 7, 9.
- Per-entity serialization (seq fence; lock deferred to Plan 3) → Task 10.
- Crash-safety split-step (ADR-0015) → Tasks 4 (mechanic) + 8 (gate).
- Testing strategy items 1-6 map to: item 1 (feature fixture full lifecycle) → Task 6 (dispatcher-driven, with Task 5 proving one transition first); item 2 (guarded routing) → Tasks 5/6; item 3 (HITL resume) → Task 9; item 4 (escalation race) → Task 7; item 5 (per-entity serialization) → Task 10; item 6 (lean record + audit) → asserted across Tasks 5-6's log checks. Items 7 (schema validation) and 8 (policy acceptance) are Plan 1/Plan 4 respectively — noted, not in Plan 2.

**Density gradient (deliberate, not placeholders):** full code for the grounded engine changes (Task 1 Save fix + runtime restructure, Task 2 ISO-8601, Task 3 `PublishEventStep`). Tasks 4-10 carry the exact test contracts (the observable-state assertions that ARE the gates) plus the named templates to mirror (`WaitForStrategy`, `DelayStrategy`, `FeatureLifecycleTests`, `WaitForDurabilityTests`, `TimerDurabilityTests`); the durable-orchestration internals are established test-first because their subtle parts — split-step boundary, epoch gate, recovery idempotency — must be proven against a real Postgres, not asserted from a template. The front-loaded risk (Task 4) resolves the one genuinely-unproven mechanic before Tasks 5-8 build on it.

**Type consistency:** `IEntityStore.Save` non-mutating contract (Task 1) is what Tasks 5-10's single-write transition depends on. `PublishEventStep{EventName,EventKey,PayloadPath}` (Task 3) is wired by `PublishEventStrategy` (Task 3) and consumed by the escalation-timer workflow (Task 7). The epoch gate has ONE home (dispatcher, Task 6) referenced by `ApplyTransitionStep` (Task 5). `armedSeq` stamped by `EnterStateStep` (Task 7) is read by the dispatcher (Task 6). `StateEventInput` (Task 5) is the transition workflow's `Data` shape seeded by the dispatcher (Task 6).

**Open question for the parent/human:** Task 5 assumes the transition workflow can resolve `IEntityStore` through a DI scope opened inside a `StepBody` (via injected `IServiceScopeFactory`). If workflow-core's step construction makes `IServiceScopeFactory` injection awkward, the fallback is the dispatcher opening the scope and passing a scoped store into the workflow `Data`/context — decide during Task 5 if Task 4's reentrancy proof surfaces any DI-scope friction.
