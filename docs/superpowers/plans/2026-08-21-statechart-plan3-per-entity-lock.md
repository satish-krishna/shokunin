# Statechart Per-Entity Lock Implementation Plan (Plan 3)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Turn Plan 2's "correct but the loser drops" per-entity serialization into transparent serialization by wrapping each transition in a per-entity distributed lock, and close the concurrency and store-parity gaps ADR-0022 deferred to Plan 3.

**Architecture:** `StatechartDispatcher.Dispatch` acquires a single-instance Redis lock keyed on the entity, then runs the transition SYNCHRONOUSLY to completion via `ISyncWorkflowRunner.RunWorkflowSync(TransitionWorkflow.Id, …, persistSate: true)`, then releases. Persistence stays ON, so ADR-0022's split-step crash recovery is preserved unchanged (recovery is the background host resuming a sync-persisted instance). The Redis lock buys transparency and, by making "concurrent advance" impossible, closes the ADR-0022 (a) double-launch and (c) epoch-gate-TOCTOU windows by construction; the `seq` fence stays the correctness backstop (the Kleppmann fencing token Redlock cannot provide). Two ADR-0022 store/lifecycle carry-forwards fold in: (b) a provider-supplied unique-violation classifier for `EfEntityStore.Create`, and (d) cancellation of a state's armed escalation timer/bridge on exit.

**Tech Stack:** .NET 10 (SDK 10.0.102), workflow-core 3.14.0 (unmodified), StackExchange.Redis, `WorkflowCore.Persistence.PostgreSQL`/EF Core 8, Newtonsoft JSON (`JObject` data), xUnit + FluentAssertions + Testcontainers.PostgreSql + Testcontainers.Redis.

**Spec:** `docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md` (see the "Per-entity serialization — the tallest pole" section and its 2026-08-21 Plan 3 design notes; ADR-0015 transition-as-short-workflow, ADR-0017 guards, ADR-0018 lean/serialized writes + seq fence, ADR-0019 HITL + escalation timer, ADR-0021 provider-agnostic persistence adapters, ADR-0022 durable transition + dispatcher + the deferred gaps this plan closes).

## Global Constraints

- **Never fork workflow-core** (ADR-0002). The lock is external (Redis) and the transition runs through the public `ISyncWorkflowRunner`; both are public extension points. If a durable mechanic cannot be reached through the public API, that is a wall to surface and redesign around — never a fork.
- **The engine (`Shokunin.Workflows`) stays domain-agnostic.** Nothing named `entity`, `statechart`, `transition`, or `seq` may appear in it. The lock's statechart-side port and the dispatcher wiring live in `engine/src/Shokunin.Statecharts`; the Redis implementation lives in its own adapter library, chosen at the composition root, never auto-discovered (ADR-0021 philosophy).
- **The `seq` fence is the correctness backstop, always.** The Redis lock is single-instance and provides mutual exclusion, NOT monotonic fencing tokens (Kleppmann). Correctness never rests on Redis: every entity write still goes through the `seq`-fenced `Save`/`SaveWithLog`. No test or doc may claim the lock alone makes anything exactly-once, or that it protects an activity's side effects (that is Plan 4's idempotent-activity job).
- **Behavior tests on real Postgres + real Redis** (Testcontainers), asserting observable state — the persisted entity row, the transition log, published events, `WorkflowStatus` — never internal counters. The transparent-serialize outcome, the single-launch outcome, and crash recovery are the safety-critical claims and are guarded by observable behavior (a green suite here has shipped fake-green before).
- **.NET 10**, SDK pinned **10.0.102** via `global.json`. Build/test with `dotnet test Shokunin.sln -maxcpucount:1` — the flag is mandatory (cross-project ephemeral-DB/Redis contention; CLAUDE.md).
- **Central package management**: versions in `Directory.Packages.props`; versionless `<PackageReference>`s.
- **Scope boundary:** Failed/TimedOut `EntityStatus` wiring is Plan 4 (terminal-outcome semantics need a real failing activity). Idempotent activities are Plan 4 (the side-effect half of exactly-once). The host-level cluster lock is a later sub-project. Do not build ahead into those.
- Docs: US English, no hard word-wrap (one line per paragraph).

---

### Task 1: The `IEntityLock` port, the single-instance Redis implementation, and the Redis test fixture

Build the lock primitive and prove it in isolation before any dispatcher wiring. The port is deliberately generic (`Acquire(string key, …)` — no entity/seq knowledge) so the later host lock can reuse the same primitive; it lives in `Shokunin.Statecharts` for now because the dispatcher is its only consumer, and is hoisted to a shared location when the second consumer (the host lock) arrives.

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Locking/IEntityLock.cs`
- Create: `engine/src/Shokunin.Statecharts/Locking/IEntityLockHandle.cs`
- Create: `engine/src/Shokunin.Statecharts.Redis/Shokunin.Statecharts.Redis.csproj` (new adapter library, references `Shokunin.Statecharts` + StackExchange.Redis)
- Create: `engine/src/Shokunin.Statecharts.Redis/RedisEntityLock.cs`
- Create: `engine/src/Shokunin.Statecharts.Redis/RedisLockRegistration.cs` (the `AddRedisEntityLock(connectionString)` composition-root extension)
- Modify: `Directory.Packages.props` (add `StackExchange.Redis`, `Testcontainers.Redis`)
- Modify: `Shokunin.sln` (add the new project; use `dotnet sln add` — SDK 10.0.102 is pinned precisely because the machine default has a `dotnet sln add` bug)
- Create: `engine/tests/Shokunin.Statecharts.Redis.Tests/Shokunin.Statecharts.Redis.Tests.csproj`
- Create: `engine/tests/Shokunin.Statecharts.Redis.Tests/RedisFixture.cs`
- Create: `engine/tests/Shokunin.Statecharts.Redis.Tests/RedisEntityLockTests.cs`

**Interfaces:**
- Produces: `IEntityLock { Task<IEntityLockHandle> Acquire(string key, TimeSpan ttl, TimeSpan wait, CancellationToken ct); }` in `Shokunin.Statecharts.Locking`.
- Produces: `IEntityLockHandle : IAsyncDisposable` — disposing releases the lock (compare-and-delete; a no-op if the lease already expired and was re-taken).
- Produces: `RedisEntityLock(IConnectionMultiplexer redis)` implementing `IEntityLock`; `AddRedisEntityLock(this IServiceCollection, string connectionString)` registering `IConnectionMultiplexer` (singleton) + `IEntityLock -> RedisEntityLock` (singleton).
- Consumes: nothing from other tasks.

- [ ] **Step 1: Add the packages**

In `Directory.Packages.props`, under the `<!-- Library -->` group add `StackExchange.Redis` and under `<!-- Tests -->` add `Testcontainers.Redis`:

```xml
<PackageVersion Include="StackExchange.Redis" Version="2.8.16" />
<PackageVersion Include="Testcontainers.Redis" Version="4.0.0" />
```

(Match the `Testcontainers.PostgreSql` major already pinned at 4.0.0 for the Redis Testcontainers package.)

- [ ] **Step 2: Define the port**

`engine/src/Shokunin.Statecharts/Locking/IEntityLockHandle.cs`:

```csharp
using System;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Locking;

/// <summary>
/// A held per-entity lock. Disposing releases it. Release is a compare-and-delete: it only frees the
/// lease if this handle still owns it, so a handle whose TTL already expired and was re-taken by
/// another holder is a harmless no-op on dispose (never frees someone else's lease).
/// </summary>
public interface IEntityLockHandle : IAsyncDisposable
{
}
```

`engine/src/Shokunin.Statecharts/Locking/IEntityLock.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Locking;

/// <summary>
/// A distributed, per-key mutual-exclusion lock (Plan 3). Deliberately generic — it knows nothing of
/// entities or <c>seq</c> — so the later host-level cluster lock can reuse the same primitive. It
/// provides mutual exclusion only, NOT monotonic fencing tokens (single-instance Redis; Kleppmann):
/// correctness in the statechart runtime still rests on the <c>seq</c> fence, never on this lock.
/// </summary>
public interface IEntityLock
{
    /// <summary>
    /// Acquires the lock for <paramref name="key"/>, waiting up to <paramref name="wait"/> for a
    /// current holder to release. The lease self-expires after <paramref name="ttl"/> so a crashed
    /// holder cannot wedge the key forever. Throws <see cref="TimeoutException"/> if the wait elapses
    /// without acquiring.
    /// </summary>
    Task<IEntityLockHandle> Acquire(string key, TimeSpan ttl, TimeSpan wait, CancellationToken ct);
}
```

- [ ] **Step 3: Create the Redis adapter project + the `RedisFixture`, and write the failing lock unit tests**

Scaffold `engine/src/Shokunin.Statecharts.Redis` (references `Shokunin.Statecharts` and a versionless `StackExchange.Redis`) and `engine/tests/Shokunin.Statecharts.Redis.Tests` (references the adapter + `Testcontainers.Redis`, xUnit, FluentAssertions). Add both to `Shokunin.sln` with `dotnet sln add`.

`RedisFixture.cs` (mirror `PostgresFixture` exactly, swapping the container type):

```csharp
using System;
using System.Threading.Tasks;
using Testcontainers.Redis;
using Xunit;

namespace Shokunin.Statecharts.Redis.Tests;

public sealed class RedisFixture : IAsyncLifetime
{
    private RedisContainer? _container;

    public string ConnectionString =>
        _container?.GetConnectionString()
        ?? throw new InvalidOperationException("RedisFixture has not been initialized.");

    public async Task InitializeAsync()
    {
        _container = new RedisBuilder().Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}
```

`RedisEntityLockTests.cs` — four facts on a real Redis (each uses a unique key so the class can run without cross-test contention):

```csharp
public class RedisEntityLockTests : IClassFixture<RedisFixture>
{
    // helper: var redis = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
    //         var lock = new RedisEntityLock(redis);
    // Use a short ttl (e.g. 2s) and short wait (e.g. 1s) so the timeout case is fast.

    // 1. Acquire on a free key returns a handle; disposing it frees the key (a second Acquire then succeeds immediately).
    // 2. A second Acquire on a HELD key throws TimeoutException once `wait` elapses (the first handle is not disposed).
    // 3. After the first handle IS disposed, a second Acquire on the same key succeeds.
    // 4. Two DIFFERENT keys never contend: both Acquire concurrently, both get a handle, no timeout.
    // 5. TTL self-expiry: acquire with ttl=1s, do NOT dispose, wait > 1s, a second Acquire succeeds
    //    (proves a crashed holder cannot wedge the key) — and disposing the FIRST (now-expired) handle
    //    afterwards does NOT free the second holder's lease (compare-and-delete by token).
}
```

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~RedisEntityLockTests"` → FAIL (`RedisEntityLock` not implemented).

- [ ] **Step 4: Implement `RedisEntityLock`**

`engine/src/Shokunin.Statecharts.Redis/RedisEntityLock.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Locking;
using StackExchange.Redis;

namespace Shokunin.Statecharts.Redis;

/// <summary>
/// Single-instance Redis per-key lock (Plan 3): `SET key token NX PX ttl` to acquire, a Lua
/// compare-and-delete to release. NOT multi-master Redlock — no independent masters run yet, so
/// Redlock's ceremony buys nothing, and Redlock provides no fencing token regardless (Kleppmann); the
/// statechart runtime's `seq` fence is the fencing token. Mutual exclusion only.
/// </summary>
public sealed class RedisEntityLock : IEntityLock
{
    // Release only if we still own the lease: prevents freeing a lease that already TTL-expired and was
    // re-taken by another holder.
    private const string ReleaseScript =
        "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    private readonly IConnectionMultiplexer _redis;
    public RedisEntityLock(IConnectionMultiplexer redis) => _redis = redis;

    public async Task<IEntityLockHandle> Acquire(string key, TimeSpan ttl, TimeSpan wait, CancellationToken ct)
    {
        var db = _redis.GetDatabase();
        var redisKey = (RedisKey)$"lock:{key}";
        var token = (RedisValue)Guid.NewGuid().ToString("N"); // unique per acquisition; released only by the holder that set it
        var giveUp = DateTime.UtcNow + wait;

        while (true)
        {
            if (await db.StringSetAsync(redisKey, token, ttl, When.NotExists).ConfigureAwait(false))
                return new Handle(db, redisKey, token);

            if (DateTime.UtcNow >= giveUp)
                throw new TimeoutException($"Could not acquire entity lock '{key}' within {wait}.");

            ct.ThrowIfCancellationRequested();
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    private sealed class Handle : IEntityLockHandle
    {
        private readonly IDatabase _db;
        private readonly RedisKey _key;
        private readonly RedisValue _token;
        public Handle(IDatabase db, RedisKey key, RedisValue token) => (_db, _key, _token) = (db, key, token);

        public async ValueTask DisposeAsync() =>
            await _db.ScriptEvaluateAsync(ReleaseScript, new[] { _key }, new[] { _token }).ConfigureAwait(false);
    }
}
```

`RedisLockRegistration.cs`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Statecharts.Locking;
using StackExchange.Redis;

namespace Shokunin.Statecharts.Redis;

public static class RedisLockRegistration
{
    /// <summary>
    /// Registers the Redis-backed <see cref="IEntityLock"/> at the composition root (never
    /// auto-discovered — ADR-0021 philosophy). The multiplexer is a singleton (StackExchange.Redis is
    /// built to be shared); the lock is stateless over it.
    /// </summary>
    public static IServiceCollection AddRedisEntityLock(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(connectionString));
        services.AddSingleton<IEntityLock, RedisEntityLock>();
        return services;
    }
}
```

- [ ] **Step 5: Run — verify PASS**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~RedisEntityLockTests"` → PASS (all five facts).

- [ ] **Step 6: Commit**

```bash
git add Directory.Packages.props Shokunin.sln engine/src/Shokunin.Statecharts/Locking engine/src/Shokunin.Statecharts.Redis engine/tests/Shokunin.Statecharts.Redis.Tests
git commit -m "feat(statecharts): IEntityLock port + single-instance Redis lock with Testcontainers proof"
```

---

### Task 2: Prove the sync-run transition mechanic — `RunWorkflowSync(persistSate: true)` (front-loaded risk)

Before rewiring `Dispatch`, prove the load-bearing mechanic in isolation: `ISyncWorkflowRunner.RunWorkflowSync(TransitionWorkflow.Id, …, persistSate: true)` runs one transition to completion on the calling thread AND persists it (so the background host can recover it). No existing code runs a transition synchronously — the dispatcher uses fire-and-forget `host.StartWorkflow`. If this mechanic does not compose, that is the wall: STOP, record exactly how it fails, and fall back to the dispatcher awaiting a fire-and-forget `StartWorkflow` to a terminal `WorkflowStatus` under the lock (correctness identical; only the "no polling" cleanliness is lost).

**Files:**
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/SyncTransitionRunTests.cs`

**Interfaces:**
- Consumes: `PostgresFixture`, `TestDb`, `AddPostgresPersistence`, `TransitionWorkflow` (`Id`, `Build()`), `StateEventInput`, `IEntityStore`, a scripted `IActivityLauncher`, and `ISyncWorkflowRunner` (WorkflowCore.Interface) resolved from the provider.
- Produces: nothing consumed downstream; this is a proving gate that stays as a regression guard for the mechanic.

- [ ] **Step 1: Write the proving test** (mirror `DispatcherLifecycleTests.BuildHost` for host construction, minus the dispatcher)

```csharp
[Fact]
public async Task RunWorkflowSync_applies_one_transition_to_completion_and_persists_on_postgres()
{
    // Build host as in DispatcherLifecycleTests.BuildHost (AddPostgresPersistence, the engine
    // singletons, ApplyTransitionStep/EnterStateStep transients, a NoOp or Scripted IActivityLauncher).
    // EnsureCreated(); seed entity "f1" directly in "build" (seq=0, riskLevel=high) via IEntityStore.
    // register TransitionWorkflow.Build(); host.Start();

    var syncRunner = provider.GetRequiredService<ISyncWorkflowRunner>();
    var input = new StateEventInput { EntityId = "f1", Type = "build.failed", By = "user:a" };

    var instance = await syncRunner.RunWorkflowSync(
        TransitionWorkflow.Id, 1, input, reference: null, timeOut: TimeSpan.FromSeconds(30), persistSate: true);

    // (1) It ran to completion synchronously — the returned instance is Complete.
    instance.Status.Should().Be(WorkflowStatus.Complete);

    // (2) The entity actually advanced (the write landed): reload from the store.
    using var scope = provider.CreateScope();
    var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
    var entity = store.Load("f1");
    entity!.Seq.Should().Be(1);
    entity.State.Should().Be("build"); // build.failed self-loop
    store.Log("f1").Should().ContainSingle();

    // (3) It PERSISTED (crash recovery would work): the same instance id is retrievable from the
    // persistence provider after the run, proving persistSate:true wrote pointers, not in-memory only.
    var persistence = provider.GetRequiredService<IPersistenceProvider>();
    var reloaded = await persistence.GetWorkflowInstance(instance.Id);
    reloaded.Should().NotBeNull();
    reloaded!.Status.Should().Be(WorkflowStatus.Complete);
}
```

- [ ] **Step 2: Run it on Postgres**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~SyncTransitionRunTests"`
Expected: PASS. **If `ISyncWorkflowRunner` does not resolve** (not registered by `AddWorkflow`/`AddPostgresPersistence`), register it explicitly and note it in the host-wiring task; **if `RunWorkflowSync` hangs, or returns without persisting** (step 3 fails), that is the wall — STOP, record how it fails, and switch Task 3 to the fire-and-forget-await fallback above.

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Statecharts.Durable.Tests/SyncTransitionRunTests.cs
git commit -m "test(statecharts): prove RunWorkflowSync(persistSate:true) applies+persists one transition on Postgres"
```

---

### Task 3: Wire the lock + sync-run into `StatechartDispatcher.Dispatch` — the double-launch gate

Rewire `Dispatch` to acquire the per-entity lock, move the epoch gate INSIDE the lock (closing the (c) TOCTOU by construction), and run the transition via `RunWorkflowSync(persistSate: true)`. The observable gate is carry-forward (a): two concurrent events entering an activity state launch the activity exactly ONCE. This task also fixes the existing dispatcher test doubles that dispatch on-stack (the off-stack invariant), because wiring the lock deadlocks them otherwise.

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs` (constructor + `Dispatch`)
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/DispatcherLifecycleTests.cs` (dispatch off-stack in `ChainingActivityLauncher`; register `IEntityLock`)
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/DoubleLaunchSerializeTests.cs`
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/RedisFixture.cs` (mirror the Redis.Tests one; this project needs its own copy — fixtures are not public across projects, same as `PostgresFixture`)

**Interfaces:**
- Consumes: `IEntityLock`/`IEntityLockHandle` (Task 1), `ISyncWorkflowRunner`, `RedisEntityLock` + `AddRedisEntityLock` (Task 1), `PostgresFixture`, `RedisFixture`.
- Produces (dispatcher constructor, consumed by every dispatcher test's `BuildHost` and the later host-wiring task): `StatechartDispatcher(IServiceScopeFactory scopeFactory, StatechartDefinition def, Func<DateTimeOffset> clock, ISyncWorkflowRunner syncRunner, IEntityLock entityLock)`. `IWorkflowHost` is dropped from the constructor — `Dispatch` no longer calls `host.StartWorkflow`, and `Create` never used it.
- Produces: `Dispatch` now blocks until the transition completes (it was fire-and-forget). Callers that dispatch from within an activity launch MUST do so off-stack (the off-stack invariant, Task 6).

- [ ] **Step 1: Write the failing double-launch gate**

`DoubleLaunchSerializeTests.cs` — model host construction on `ConcurrentEventsSerializeTests.BuildHost` (it already has the `RacingGate`/`RacingEntityStore` race-forcer and a launcher double), but:
- register the Redis lock: `services.AddRedisEntityLock(redisFixture.ConnectionString);`
- use a launcher that makes its launches OBSERVABLE without an internal counter: reuse `ScriptedActivityLauncher` (publishes `"activity.launched"` keyed by entity id per launch), and count launches by the transition log / a parked observer — see the assertion note below.

The scenario: seed "f1" in an activity-bearing state entered by two concurrent events. The cleanest fixture reuse: seed in `build` (riskLevel high); `build` has an activity. Dispatch `build.failed` twice (self-loop, re-enters `build`, re-launches the `build` activity each entry). Under the lock, the two dispatches serialize: entry 1 launches, entry 2 launches — that is TWO legitimate launches across TWO entries, not the bug. The (a) bug is TWO launches for ONE entry. To isolate ONE entry raced by two events, use two DIFFERENT events that resolve to the SAME single target entry:

- Seed "f1" in `plan` (human-gated, no activity), then dispatch `prd.approved` — a single transition into `build` (which has an activity). Race that ONE transition with a duplicate `prd.approved` (a real double-submit). Both resolve `plan --prd.approved--> build`; the seq fence lets one write land. Without the lock, BOTH `EnterStateStep`s can run (each re-reads the live entity, now in `build`, and launches the `build` activity) → the activity launches TWICE for one entry. With the lock, only one transition runs at all (the other waits, reloads `build`, finds `prd.approved` unhandled from `build`, no-ops) → the activity launches ONCE.

Assertion (observable, no counters): a parked `waitFor` observer on `ScriptedActivityLauncher.EventName` ("activity.launched") keyed "f1" — count how many distinct launches were published for the single `plan->build` entry. Because workflow-core delivers a published event to every matching subscription, prefer asserting on the TRANSITION LOG instead: after both dispatches settle, `store.Log("f1")` has exactly ONE `plan-prd.approved->build` hop (never two), AND the entity is at `seq=1`. The double-LAUNCH itself is then asserted via a launcher that records each launch as an appended, observable marker — simplest reliable form: a launcher that, on each `Launch`, does one `store.AppendLog` of a synthetic marker record OR publishes a uniquely-keyed event per launch `(entityId, entryCount)` a set of observers count. Pin the exact observable during the RED cycle; the target is **exactly one launch for the single logged entry**.

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~DoubleLaunchSerializeTests"` → FAIL against current fire-and-forget `Dispatch` (the activity launches twice for the one entry).

**WARNING — the `RacingGate` barrier gates on `Load` and DEADLOCKS under the lock.** `ConcurrentEventsSerializeTests`' `RacingGate` blocks the first two `Load` calls on a `Barrier(2)`. Once the lock serializes at `Dispatch`, only one transition ever reaches `Load` at a time, so the barrier's second party never arrives and it times out (20s). Do NOT reuse the Load-gating barrier for a lock test. Force contention at the LOCK instead: dispatch both events concurrently (two un-awaited `Dispatch` calls) and let the real Redis lock serialize them — the lock IS the thing under test, so no artificial `Load` rendezvous is needed. If a deterministic pre-lock RED requires forcing, gate a test-only `IEntityLock` decorator that rendezvouses both callers at the moment of `Acquire` (before delegating to the real lock), never at `Load`.

- [ ] **Step 2: Fix the on-stack dispatch in the existing lifecycle test (or it deadlocks once the lock lands)**

In `DispatcherLifecycleTests`, `ChainingActivityLauncher.Launch` calls `_dispatcher.Dispatch(...)` synchronously, on the transition's own stack, inside the lock. Once `Dispatch` acquires the entity lock and runs synchronously, that nested call re-acquires the same key → self-deadlock. Change it to dispatch OFF-STACK so the current transition completes and releases the lock first:

```csharp
public Task Launch(string activityId, EntityInstance entity)
{
    StateEvent? next = activityId switch
    {
        "build-wf" => ++_builds == 1 ? new StateEvent("build.failed") : new StateEvent("build.succeeded"),
        "test-wf" => new StateEvent("test.passed"),
        "deploy-wf" => new StateEvent("deploy.succeeded"),
        _ => null,
    };
    // Off-stack: a real activity is a separate durable workflow whose COMPLETION (later, on the host's
    // own threads) dispatches the next event — never synchronously within the launching transition.
    // This test double models that with a detached Task so Launch returns immediately, the current
    // transition completes and releases the entity lock, and the next Dispatch then acquires cleanly.
    if (next is not null) _ = Task.Run(() => _dispatcher.Dispatch(entity.Id, next));
    return Task.CompletedTask;
}
```

Also add `services.AddRedisEntityLock(...)` to `DispatcherLifecycleTests.BuildHost` and thread a `RedisFixture` into the class (it becomes `IClassFixture<PostgresFixture>, IClassFixture<RedisFixture>`). The lifecycle assertions are unchanged — it still polls to `done` with the five ordered hops — proving the chain still works through the lock via off-stack dispatch.

- [ ] **Step 3: Implement the lock + sync-run wiring in `Dispatch`**

```csharp
public async Task Dispatch(string entityId, StateEvent evt)
{
    var key = $"{_def.EntityType}:{entityId}";
    await using var handle = await _entityLock.Acquire(
        key, ttl: TimeSpan.FromSeconds(30), wait: TimeSpan.FromSeconds(30), CancellationToken.None);

    // The epoch gate now lives INSIDE the lock (closes the ADR-0022 (c) TOCTOU: no concurrent event can
    // advance seq between this check and the transition's own write, because that event would be
    // blocked on this same lock). Same load-and-compare as before, just fenced by the lock.
    if (evt.ArmedSeq is { } armedSeq)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
        var current = store.Load(entityId);
        if (current is null || current.Seq != armedSeq) return; // dropped under the lock — no transition
    }

    var input = new StateEventInput
    {
        EntityId = entityId,
        Type = evt.Type,
        Payload = evt.Payload,
        By = evt.By,
    };

    // Run the transition SYNCHRONOUSLY to completion under the lock, persistSate:true so the split-step
    // instance is still persisted per pointer and ADR-0022 crash recovery is preserved. The transition
    // does not park (EnterStateStep launches the activity/timer via StartWorkflow and returns), so it
    // runs start-to-finish here; the child activity/timer/bridge workflows go on the background host
    // queue and run off this stack.
    await _syncRunner.RunWorkflowSync(
        TransitionWorkflow.Id, 1, input, reference: null,
        timeOut: TimeSpan.FromSeconds(30), persistSate: true);
}
```

Update the constructor: drop `IWorkflowHost`, add `ISyncWorkflowRunner syncRunner` and `IEntityLock entityLock`; store them. Keep the initial-activity fail-fast, `Create`, and the `_validator` exactly as they are.

- [ ] **Step 4: Run — verify PASS**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~DoubleLaunchSerializeTests|FullyQualifiedName~DispatcherLifecycleTests"`
Expected: PASS — the activity launches exactly once for the single raced entry, and the full lifecycle still walks to `done` through the lock with off-stack dispatch. If the lifecycle test hangs, an on-stack dispatch remains somewhere (grep the test doubles for a synchronous `Dispatch` call inside `Launch`).

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs engine/tests/Shokunin.Statecharts.Durable.Tests/DoubleLaunchSerializeTests.cs engine/tests/Shokunin.Statecharts.Durable.Tests/DispatcherLifecycleTests.cs engine/tests/Shokunin.Statecharts.Durable.Tests/RedisFixture.cs
git commit -m "feat(statecharts): per-entity lock + sync-run in Dispatch — closes double-launch, epoch gate under lock"
```

---

### Task 4: The transparent-serialize gate — the loser waits and applies, it does not Terminate

The headline Plan 3 behavior change. `ConcurrentEventsSerializeTests` (Plan 2) proves two concurrent valid events leave the loser Terminated at `seq=1`. This task proves the complement under the lock: two concurrent valid events both APPLY — the loser blocks, reloads the winner's new state, and transitions onto it — so the entity ends at `seq=2` with both hops logged and neither instance Terminated.

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/TransparentSerializeTests.cs`
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/ConcurrentEventsSerializeTests.cs` (update its remarks: the "acceptable, not transparent" note now has a transparent sibling proving the lock closes it; the Plan 2 test itself is UNCHANGED and stays green — it drives raw `host.StartWorkflow`, bypassing the dispatcher lock, so it still proves the bare `seq` fence)

**Interfaces:**
- Consumes: `IStatechartDispatcher` (now lock-wired, Task 3), `AddRedisEntityLock`, `PostgresFixture`, `RedisFixture`.
- Produces: nothing downstream.

- [ ] **Step 1: Write the failing transparent-serialize gate**

Drive through the DISPATCHER (the lock lives there — raw `host.StartWorkflow` bypasses it). Two events that both remain valid when serialized in EITHER order, so the assertion is order-independent: seed "f1" in `build` (riskLevel high) and dispatch `build.failed` TWICE. `build.failed` is an unconditional self-loop `build->build`, valid from `build` regardless of what the other event did — so whichever wins the lock first, the second still applies from `build`.

```csharp
[Fact]
public async Task Two_concurrent_valid_events_both_apply_transparently_under_the_lock_on_postgres()
{
    // Host: DispatcherLifecycleTests.BuildHost shape + AddRedisEntityLock + a NoOp IActivityLauncher
    //   (build's activity launch is irrelevant here — this asserts on the entity row + log only).
    // Seed "f1" in "build" (seq=0, riskLevel=high) directly via IEntityStore.
    // register TransitionWorkflow.Build(); host.Start().

    var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

    // Both dispatched concurrently (NOT awaited in sequence) — the lock serializes them. Neither uses
    // ArmedSeq, so the epoch gate is skipped; both are ordinary events contending on the "f1" lock.
    var a = dispatcher.Dispatch("f1", new StateEvent("build.failed", By: "user:a"));
    var b = dispatcher.Dispatch("f1", new StateEvent("build.failed", By: "user:b"));
    await Task.WhenAll(a, b);

    using var scope = provider.CreateScope();
    var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
    var entity = store.Load("f1");
    var log = store.Log("f1");

    // Both applied: seq advanced by TWO, two log hops, none dropped. (Under Plan 2's bare fence this
    // would be seq=1 with one Terminated instance — the RED state this task closes.)
    entity!.Seq.Should().Be(2);
    entity.State.Should().Be("build");
    log.Should().HaveCount(2);
    log.Should().OnlyContain(r => r.From == "build" && r.Event == "build.failed" && r.To == "build");
    log.Select(r => r.By).Should().BeEquivalentTo(new[] { "user:a", "user:b" });
}
```

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~TransparentSerializeTests"` → **This should PASS immediately if Task 3 wired the lock correctly** (the lock already serializes both to completion). If it FAILS with `seq=1` / one hop, the two `Dispatch` calls are not both completing — check that `Dispatch` awaits `RunWorkflowSync` and that `Task.WhenAll` observes both. (This task's RED was demonstrated by `ConcurrentEventsSerializeTests` under the bare fence; here the lock's job is to make BOTH apply.)

- [ ] **Step 2: Verify PASS and update the Plan 2 test's remarks**

Confirm green. Then edit `ConcurrentEventsSerializeTests`' class remarks: the "Plan 3's fenced lock is what turns this into transparent serialization" sentence now cites `TransparentSerializeTests` as the proof that it did. Do not change that test's behavior or assertions — it drives raw `host.StartWorkflow` (bypassing the dispatcher lock) precisely to keep proving the bare `seq` fence is correct on its own.

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Statecharts.Durable.Tests/TransparentSerializeTests.cs engine/tests/Shokunin.Statecharts.Durable.Tests/ConcurrentEventsSerializeTests.cs
git commit -m "test(statecharts): transparent serialization — both concurrent events apply under the lock (seq=2, no drop)"
```

---

### Task 5: Re-prove crash recovery through the new sync-run Dispatch path (ADR-0022 preserved)

ADR-0022's crash-recovery guarantee (`TransitionCrashRecoveryTests`) was proven against fire-and-forget `StartWorkflow`. `Dispatch` now runs the transition via `RunWorkflowSync(persistSate: true)`. The guarantee must be re-proven against the new path: a crash between `ApplyTransition`'s committed write and `EnterState`'s launch still recovers without double-applying or dropping the activity — recovery now being the background host resuming the sync-persisted instance.

**Files:**
- Modify OR add alongside: `engine/tests/Shokunin.Statecharts.Durable.Tests/TransitionCrashRecoveryTests.cs` (add a dispatcher-driven crash case; keep the existing direct-`StartWorkflow` case as-is if it still holds, or supersede it — decide during the RED cycle based on whether the sync-run path can be driven to the same mid-transition window)

**Interfaces:**
- Consumes: `IStatechartDispatcher` (lock-wired), `PostgresFixture`, `RedisFixture`, `TestDb`, the mid-transition abandonment technique the existing `TransitionCrashRecoveryTests` documents (host abandoned, never `Stop()`ed — `IWorkflowHost.Stop()` deadlocks on a genuinely in-flight step; see NOTES.md).

- [ ] **Step 1: Study the existing crash test, then write the dispatcher-driven crash case**

Read `TransitionCrashRecoveryTests` first — it already documents the faithful crash simulation (drive to the window between `ApplyTransition` completing and `EnterState`'s launch becoming observable, abandon host1 without `Stop()`, bring host2 up on the same Postgres, assert `seq==1`/one log entry/activity launched exactly once). The new case drives the transition through `dispatcher.Dispatch` (which now runs it synchronously under the lock, persistSate:true) on host1, forces the same mid-transition abandonment, and asserts the same observable recovery on host2. Because `Dispatch` blocks on the sync run, forcing the window means abandoning the process while `RunWorkflowSync` is between pointers — use the same instrumentation seam the existing test uses (an `IActivityLauncher` that signals it has been entered, then the test abandons the host at that point). If the sync-run path cannot be driven to the identical window, record why and assert the strongest recoverable-state invariant the path allows (the entity is either fully un-advanced or fully advanced-with-activity-recovered — never advanced-with-activity-lost).

- [ ] **Step 2: Run on Postgres — verify PASS**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~TransitionCrashRecoveryTests"`
Expected: PASS — no double-apply (`seq==1`, one log entry), activity recovered exactly once. If recovery double-applies, `persistSate:true` is not persisting pointers as Task 2 assumed — reopen Task 2's finding. If the activity is dropped, `EnterState` is not being re-run on recovery — the split-step boundary regressed.

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Statecharts.Durable.Tests/TransitionCrashRecoveryTests.cs
git commit -m "test(statecharts): crash recovery preserved through the sync-run Dispatch path (ADR-0022)"
```

---

### Task 6: The off-stack-completion invariant — a guard test

Make the invariant Task 3 relied on explicit and regression-guarded: an activity/timer completion that dispatches SYNCHRONOUSLY within a transition run self-deadlocks on the entity lock; real launches dispatch off-stack. This is a small, fast guard so a future test double (or real launcher) that regresses to on-stack dispatch fails loudly instead of hanging a suite.

**Files:**
- Create: `engine/tests/Shokunin.Statecharts.Durable.Tests/OffStackDispatchInvariantTests.cs`

**Interfaces:**
- Consumes: `IStatechartDispatcher` (lock-wired), `AddRedisEntityLock`, `PostgresFixture`, `RedisFixture`.

- [ ] **Step 1: Write the guard test**

Two assertions on `feature.statechart.json`:
1. **On-stack dispatch deadlocks (documenting the trap):** an `IActivityLauncher` whose `Launch` calls `await _dispatcher.Dispatch(entity.Id, next)` synchronously (on the transition stack). Dispatch the entry that launches this activity; assert the outer `Dispatch` does NOT complete within a short bound (e.g. `Task.WhenAny(dispatchTask, Task.Delay(5s))` returns the delay) — the self-deadlock is real and observable. Keep this bounded so the suite never hangs.
2. **Off-stack dispatch completes:** the same scenario with `Launch` dispatching via a detached `Task.Run` (as `ChainingActivityLauncher` now does); assert the chain advances (the entity reaches the next state within a poll bound).

```csharp
// 1. on-stack: dispatchTask never completes within 5s (deadlocked on the entity lock).
//    var done = await Task.WhenAny(dispatchTask, Task.Delay(TimeSpan.FromSeconds(5)));
//    done.Should().NotBeSameAs(dispatchTask);   // proves the deadlock, without hanging the suite
// 2. off-stack: poll store.Load(id) — the entity advances past the launching state within the bound.
```

- [ ] **Step 2: Run — verify PASS** (assertion 1 sees the deadlock within the bound; assertion 2 sees progress). Then a one-line note in `StatechartDispatcher`'s `Dispatch` remarks: the lock is non-reentrant per key, so activity/timer completions MUST dispatch off-stack.

- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Statecharts.Durable.Tests/OffStackDispatchInvariantTests.cs engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs
git commit -m "test(statecharts): off-stack-completion invariant guard — on-stack dispatch self-deadlocks the entity lock"
```

---

### Task 7: (b) Provider-supplied unique-violation classifier for `EfEntityStore.Create`

Close the ADR-0022 (b) gap: a genuinely concurrent duplicate `Create` on Postgres surfaces a raw `DbUpdateException` (wrapping an unmapped `Npgsql.PostgresException` unique-violation) straight through the port, whereas `MongoEntityStore.Create` already maps its duplicate-key category to `ConcurrencyException`. Restore provider parity via a classifier the Postgres adapter supplies — keeping the EF base Npgsql-free (ADR-0021).

**Files:**
- Create: `engine/src/Shokunin.Persistence.EntityFramework/IUniqueViolationClassifier.cs`
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs` (constructor + `Create`)
- Create: `engine/src/Shokunin.Persistence.Postgres/NpgsqlUniqueViolationClassifier.cs`
- Modify: `engine/src/Shokunin.Persistence.Postgres/PostgresPersistenceRegistration.cs` (register the classifier so `EfEntityStore`'s new dependency resolves)
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/ConcurrentEventsSerializeTests.cs` (the one direct `new EfEntityStore(db)` at its `RacingEntityStore` construction now needs the classifier argument)
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/ConcurrentCreateTests.cs`

**Interfaces:**
- Produces: `IUniqueViolationClassifier { bool IsUniqueViolation(Exception ex); }` in `Shokunin.Persistence.EntityFramework`.
- Produces: `EfEntityStore(StatechartDbContext db, IUniqueViolationClassifier uniqueViolations)` — the classifier is REQUIRED (no silent no-op default; a default that never classifies would re-introduce the raw-throw silently).
- Produces: `NpgsqlUniqueViolationClassifier : IUniqueViolationClassifier` in `Shokunin.Persistence.Postgres` (this project already references Npgsql; the EF base does not).
- Consumes: nothing from other tasks.

- [ ] **Step 1: Write the failing concurrent-Create test on Postgres**

`ConcurrentCreateTests.cs` (in `Shokunin.Persistence.Postgres.Tests`, using that project's `PostgresFixture`): open TWO scopes over the same Postgres, and from two threads call `store.Create(sameId)` concurrently (force the race with a `Barrier(2)` released just before both `Create` calls). Assert exactly one succeeds and the other throws `ConcurrencyException` (NOT a raw `DbUpdateException`).

```csharp
[Fact]
public async Task Two_concurrent_creates_of_the_same_id_map_to_ConcurrencyException_on_postgres()
{
    // AddPostgresPersistence over an isolated db; EnsureCreated().
    // A Barrier(2); two Tasks each: open a scope, resolve IEntityStore, barrier.SignalAndWait(),
    //   then store.Create(new EntityInstance { Id = "dup", ... , Seq = 0 }); capture the exception.
    // Assert: exactly one task completed without throwing; the other threw ConcurrencyException.
    // (Absent the classifier the loser throws DbUpdateException — the RED state.)
}
```

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~ConcurrentCreateTests"` → FAIL (loser throws `DbUpdateException`, not `ConcurrencyException`).

- [ ] **Step 2: Define the classifier interface + map it in `Create`**

`IUniqueViolationClassifier.cs`:

```csharp
using System;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// Classifies whether a persistence exception is a unique-constraint violation, so
/// <see cref="EfEntityStore.Create"/> can map a genuinely concurrent duplicate insert to
/// <see cref="Shokunin.Statecharts.Runtime.ConcurrencyException"/> for provider parity — without the
/// provider-agnostic EF base referencing any specific ADO.NET driver (ADR-0021). The concrete
/// provider (e.g. Npgsql) supplies the implementation at the composition root.
/// </summary>
public interface IUniqueViolationClassifier
{
    bool IsUniqueViolation(Exception ex);
}
```

Modify `EfEntityStore` to take the classifier and wrap `Create`'s insert:

```csharp
public sealed class EfEntityStore(StatechartDbContext db, IUniqueViolationClassifier uniqueViolations) : IEntityStore
{
    // ...

    public void Create(EntityInstance entity)
    {
        // The Any()-then-Add pre-check still maps a SEQUENTIAL duplicate cleanly (one insert commits,
        // then a later caller's Any() observes the row). A genuinely CONCURRENT duplicate — both callers
        // observe "no row" before either insert lands — slips past that check and surfaces as a unique
        // violation on SaveChanges; the classifier maps it to the same ConcurrencyException the
        // sequential path throws, matching MongoEntityStore.Create's own duplicate-key mapping.
        if (db.Entities.AsNoTracking().Any(e => e.Id == entity.Id))
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");

        db.Entities.Add(ToRow(entity));
        try
        {
            db.SaveChanges();
        }
        catch (Exception ex) when (uniqueViolations.IsUniqueViolation(ex))
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        }
    }
    // ...
}
```

(Add `using System;` for `Exception`.)

- [ ] **Step 3: Implement the Npgsql classifier + register it**

`NpgsqlUniqueViolationClassifier.cs`:

```csharp
using System;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Postgres/Npgsql implementation of <see cref="IUniqueViolationClassifier"/>: a unique-constraint
/// violation is SQLSTATE 23505, surfaced by EF Core as a <see cref="DbUpdateException"/> wrapping a
/// <see cref="PostgresException"/>. Kept in the Postgres adapter (which already references Npgsql), so
/// the provider-agnostic EF base never does (ADR-0021).
/// </summary>
public sealed class NpgsqlUniqueViolationClassifier : IUniqueViolationClassifier
{
    public bool IsUniqueViolation(Exception ex) =>
        ex is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };
}
```

In `PostgresPersistenceRegistration`, register it as a singleton alongside the existing `IEntityStore` registration:

```csharp
services.AddSingleton<IUniqueViolationClassifier, NpgsqlUniqueViolationClassifier>();
```

Fix the one direct construction in `ConcurrentEventsSerializeTests` (`new EfEntityStore(db)` → `new EfEntityStore(db, new NpgsqlUniqueViolationClassifier())`, or resolve the classifier from the provider) so it compiles.

- [ ] **Step 4: Run — verify PASS**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~ConcurrentCreateTests|FullyQualifiedName~ConcurrentEventsSerializeTests|FullyQualifiedName~EntityStoreContractTests"`
Expected: PASS — the concurrent-Create loser now throws `ConcurrencyException`; the existing contract and serialize tests still green under the new `EfEntityStore` constructor.

- [ ] **Step 5: Commit**

```bash
git add engine/src/Shokunin.Persistence.EntityFramework/IUniqueViolationClassifier.cs engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs engine/src/Shokunin.Persistence.Postgres/NpgsqlUniqueViolationClassifier.cs engine/src/Shokunin.Persistence.Postgres/PostgresPersistenceRegistration.cs engine/tests/Shokunin.Persistence.Postgres.Tests/ConcurrentCreateTests.cs engine/tests/Shokunin.Statecharts.Durable.Tests/ConcurrentEventsSerializeTests.cs
git commit -m "feat(persistence): provider-supplied unique-violation classifier — concurrent Create maps to ConcurrencyException (EF base stays Npgsql-free)"
```

---

### Task 8: (d) Cancel a state's armed escalation timer/bridge on exit

Close the ADR-0022 (d) leak: leaving a deadline state currently leaves its armed `EscalationTimerWorkflow` + `EscalationBridgeWorkflow` pair live until the (possibly hours-long) delay elapses (a benign resource leak under the `(entityId, armedSeq)` key). Cancel the pair when the entity leaves the state. **This task is spike-first**: the armed instance ids cannot be stored on the entity row (a second entity `Save` in `EnterStateStep` would double-advance `seq` and corrupt the epoch model), so cancellation must find the pair another way — terminate-by-reference is the candidate, and it is an UNVERIFIED workflow-core capability.

**Files:**
- Test (spike): `engine/tests/Shokunin.Statecharts.Durable.Tests/TerminateByReferenceSpikeTests.cs`
- Modify (impl): `engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs` (stamp `reference` on the armed timer+bridge) and `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs` (terminate the leaving state's pair before the write, or in `EnterStateStep` after computing the exit)
- Test: `engine/tests/Shokunin.Statecharts.Durable.Tests/EscalationCancelOnExitTests.cs`

**Interfaces:**
- Consumes: `IWorkflowHost.TerminateWorkflow(string workflowId)`, the persistence provider's instance-lookup API, `EscalationTimerWorkflow.CorrelationKey`, `IStatechartDispatcher` (lock-wired).
- Produces: escalation timer/bridge instances started with `reference = EscalationTimerWorkflow.CorrelationKey(entityId, armedSeq)`; a helper that, given `(entityId, oldSeq)`, terminates the Runnable timer+bridge instances for that reference.

- [ ] **Step 1: SPIKE — can Runnable instances be found + terminated by reference on Postgres?**

`TerminateByReferenceSpikeTests.cs`: start an `EscalationBridgeWorkflow` (which parks on `waitFor`, so it stays Runnable) via `host.StartWorkflow(EscalationBridgeWorkflow.Id, data, reference: "e1:0")`; then attempt to locate it by that reference through the persistence provider and `host.TerminateWorkflow(id)` it; assert the instance reaches `Terminated`.

```csharp
// Investigate, in order of preference, whichever the 3.14.0 API actually exposes:
//   a) persistenceProvider.GetWorkflowInstances(...) / a reference-filtered query, then TerminateWorkflow(id)
//   b) host.StartWorkflow(..., reference) round-trips onto WorkflowInstance.Reference, queryable via (a)
// Assert the parked bridge ends Terminated after the by-reference terminate.
```

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~TerminateByReferenceSpikeTests"`.
**If by-reference lookup is NOT cheaply available in 3.14.0's public API: STOP.** Do not build a new per-provider armed-id side store to work around it — that is disproportionate to a benign leak. Record the finding and SURFACE it: (d) either stays a documented benign leak (deferred again, with the ADR note updated to say why) or gets an explicit scope decision from the human. Do not silently expand scope.

- [ ] **Step 2: If the spike passes — stamp the reference at arm time**

In `EnterStateStep`, pass `reference: correlationKey` to both `StartWorkflow` calls (the bridge and the timer), so both carry `reference = "{entityId}:{armedSeq}"`.

- [ ] **Step 3: Write the failing cancel-on-exit test**

`EscalationCancelOnExitTests.cs`: use a fixture where a deadline state is LEFT via a decision before the deadline fires (e.g. `feature.statechart.json`'s `deploy` state with a SHORT `after` like `"00:00:20"` so it does not fire during the test). Drive the entity INTO `deploy` (arming the pair), then dispatch `deploy.succeeded` to leave `deploy` for `done`. Assert the previously-armed timer AND bridge for `(f1, armedSeq)` are `Terminated` (not merely benign-parked). Observable: query the two instances by their `"{f1}:{armedSeq}"` reference and assert `WorkflowStatus.Terminated`.

Run → FAIL (the pair is still Runnable — nothing cancels it on exit).

- [ ] **Step 4: Implement cancel-on-exit**

The exit is known in `ApplyTransitionStep`: it loads the entity at its current (pre-write) `seq` and resolves a transition OUT of the current state. Before (or immediately after) the write, compute the LEAVING state's correlation key `EscalationTimerWorkflow.CorrelationKey(entityId, preWriteSeq)` and, if the leaving state declared a `Deadline`, terminate the timer+bridge for that reference via the Step-1 helper. Guard it: only when the leaving state has a deadline, only when the target differs from the source (a self-loop re-arms the same state — do not cancel the pair you are about to re-create; re-entry stamps a NEW `armedSeq`, so the old one is a distinct reference and SHOULD be cancelled — verify this against the self-loop case in the test). Run → PASS.

- [ ] **Step 5: Run the full escalation suite — no regressions**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~Escalation"`
Expected: PASS — `EscalationRaceTests`, `EscalationMultiDeadlineTests`, and the new `EscalationCancelOnExitTests` all green. The multi-deadline test especially must still pass: cancelling on exit must not cancel a DIFFERENT live deadline's pair (the `(entityId, armedSeq)` reference scopes each cancellation to exactly one arming).

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs engine/tests/Shokunin.Statecharts.Durable.Tests/TerminateByReferenceSpikeTests.cs engine/tests/Shokunin.Statecharts.Durable.Tests/EscalationCancelOnExitTests.cs
git commit -m "feat(statecharts): cancel a state's armed escalation timer/bridge on exit (terminate-by-reference)"
```

---

### Task 9: Reconcile the record — ADR notes, host-wiring docs, full-suite green, finish the branch

Capture the settled decisions and update the host-wiring contract, then verify the whole solution and hand off the PR.

**Files:**
- Modify: `docs/adr/0022-durable-transition-workflow-and-dispatcher.md` (a dated note: the dispatcher's execution surface is now `RunWorkflowSync(persistSate: true)` under a per-entity Redis lock, not fire-and-forget `StartWorkflow`; the (a) double-launch and (c) epoch-gate-TOCTOU gaps are closed by the lock; (b) and (d) are closed; the "Deliberate gaps / deferred" entries flip to "Enforced by" with the new test references)
- Create: `docs/adr/0023-per-entity-distributed-lock.md` (the per-entity lock decision: single-instance Redis behind `IEntityLock`, the `seq` fence as the Kleppmann backstop, renewal deferred and why, the lock buys transparency + closes (a)/(c), the off-stack-completion invariant; mirror ADR-0022's post-build format with real "Enforced by" test references)
- Modify: `NOTES.md` (host-wiring contract: a host that dispatches statechart events registers `AddRedisEntityLock(connectionString)` and, for a Postgres store, the `IUniqueViolationClassifier` via `AddPostgresPersistence`; the dispatcher constructor no longer takes `IWorkflowHost`; `ISyncWorkflowRunner` must be resolvable — note if Task 2 had to register it explicitly)
- Modify: `docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md` only if the implementation diverged from the Plan 3 design note; do NOT delete the spec (Plan 4 still argues from it)
- Delete: this plan file (scaffolding, once the work lands; the ADRs are the record) — the controller removes it at finish, not here

- [ ] **Step 1: Write the ADR-0022 note + ADR-0023**, citing the real gates: `DoubleLaunchSerializeTests`, `TransparentSerializeTests`, `TransitionCrashRecoveryTests` (through the sync-run path), `OffStackDispatchInvariantTests`, `ConcurrentCreateTests`, `EscalationCancelOnExitTests`, `RedisEntityLockTests`, `SyncTransitionRunTests`. If Task 8's spike forced (d) to stay deferred, say so honestly in both ADRs rather than claiming it closed.

- [ ] **Step 2: Update `NOTES.md`** with the new registration lines and the constructor change.

- [ ] **Step 3: Full solution green**

Run: `dotnet test Shokunin.sln -maxcpucount:1`
Expected: ALL green (the whole solution, not a filter). This is the anti-fake-green gate — the flag is mandatory (cross-project ephemeral Postgres + Redis contention). Commit.

```bash
git add docs/adr/0022-durable-transition-workflow-and-dispatcher.md docs/adr/0023-per-entity-distributed-lock.md NOTES.md docs/superpowers/specs/2026-08-20-statechart-bpm-runtime-design.md
git commit -m "docs: ADR-0023 per-entity lock; ADR-0022 sync-run-under-lock note; NOTES host-wiring for Redis lock + classifier"
```

- [ ] **Step 4: Finish the branch (PR 1 of the 3+4 pair)** — REQUIRED SUB-SKILL: Use superpowers:finishing-a-development-branch. Verify tests, present integration options; the PR is Plan 3 alone (lock + concurrency correctness + (b)/(d)). Plan 4 (idempotent activities + intake + policy acceptance) lands as PR 2 on top of this branch. The merge is the human's call.

---

## Self-Review

**Spec coverage** (against the "tallest pole" section + its 2026-08-21 Plan 3 design notes):
- Fenced per-entity lock turning "loser drops" into "loser waits" → Tasks 3 (wiring) + 4 (transparent-serialize gate).
- Lock placement = dispatcher-held around `RunWorkflowSync(persistSate: true)` → Tasks 2 (mechanic proof) + 3 (wiring).
- `seq` fence stays the correctness backstop → preserved (Tasks 3-4 do not touch the fenced `Save`/`SaveWithLog`); `ConcurrentEventsSerializeTests` stays green proving the bare fence (Task 4 Step 2).
- Single-instance Redis behind `IEntityLock`, Testcontainers Redis → Task 1.
- Renewal deferred → not built; recorded in ADR-0023 (Task 9).
- (a) double-launch closed by the lock → Task 3. (c) epoch-gate-TOCTOU closed (epoch check under the lock) → Task 3. (b) unique-violation classifier → Task 7. (d) timer/bridge cancel-on-exit → Task 8.
- Off-stack-completion invariant → Task 6.
- Crash recovery preserved (ADR-0022) → Task 5.
- Failed/TimedOut wiring is explicitly OUT (Plan 4) → Global Constraints; no task.

**Placeholder scan:** the durable/concurrency tests carry exact assertions + the named template to mirror (`ConcurrentEventsSerializeTests.BuildHost`, `DispatcherLifecycleTests`, `PostgresFixture`, `TransitionCrashRecoveryTests`) rather than fabricated full bodies, deliberately — their subtle parts (the barrier-deadlock trap, the off-stack invariant, the crash window, the observable-launch count) must be proven test-first against real Postgres + Redis, not asserted from a template that could be wrong. Full code is given for the mechanical, gettable-right-without-a-live-backend parts: the `IEntityLock` port, `RedisEntityLock`, the classifier interface + Npgsql impl, and the `Dispatch` rewrite. This mirrors Plan 2's deliberate density gradient.

**Type consistency:** `IEntityLock.Acquire(key, ttl, wait, ct) -> IEntityLockHandle` (Task 1) is what `Dispatch` consumes (Task 3). `StatechartDispatcher`'s new constructor `(scopeFactory, def, clock, syncRunner, entityLock)` (Task 3) is what every dispatcher test's `BuildHost` and the `NOTES.md` host-wiring (Task 9) must match — `IWorkflowHost` is removed. `IUniqueViolationClassifier.IsUniqueViolation(ex)` (Task 7) is implemented by `NpgsqlUniqueViolationClassifier` (Task 7) and consumed by `EfEntityStore(db, uniqueViolations)` (Task 7). `EscalationTimerWorkflow.CorrelationKey(entityId, armedSeq)` (existing) is reused as the `reference` stamped at arm (Task 8 Step 2) and recomputed at exit (Task 8 Step 4). `RunWorkflowSync(id, version, data, reference, timeOut, persistSate)` (Task 2, WorkflowCore.Interface) is the exact signature `Dispatch` calls (Task 3).

**Open question for the human/parent:** Task 8's terminate-by-reference is an unverified workflow-core 3.14.0 capability. If the Step-1 spike shows no cheap by-reference instance lookup, (d) stays a documented benign leak rather than growing a new per-provider armed-id store — surfaced for a scope decision, not silently expanded. This is the one task whose deliverability is genuinely uncertain until the spike runs.
