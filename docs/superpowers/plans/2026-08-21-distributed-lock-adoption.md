# DistributedLock Adoption (unified lock substrate) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the hand-rolled single-provider `RedisEntityLock` with madelson's DistributedLock behind the existing `IEntityLock` port, and back **both** the statechart per-entity lock **and** workflow-core's host-level lock with the **same store** the deployment already runs (Postgres advisory locks or MongoDB locks) — removing Redis from the architecture entirely.

**Architecture:** One provider-agnostic adapter (`DistributedLockEntityLock`) wraps Medallion's `IDistributedLockProvider` to satisfy the statechart `IEntityLock` port; a second adapter (`WorkflowCoreDistributedLockProvider`) wraps the same Medallion provider to satisfy workflow-core's own `IDistributedLockProvider`. Per-deployment registration (`AddPostgresLocking` / `AddMongoLocking`) constructs the one Medallion provider for that deployment's store and wires both adapters. The `seq` fence remains the correctness backstop exactly as in ADR-0023; this is a build-vs-buy and substrate-unification change, not a correctness change.

**Tech Stack:** .NET 10, workflow-core 3.14.0, `DistributedLock.Core` + `DistributedLock.Postgres` + `DistributedLock.MongoDB` (Medallion), Npgsql, MongoDB.Driver, xUnit + FluentAssertions + Testcontainers.PostgreSql + EphemeralMongo.

**Spec:** This plan; the settled design is captured as **ADR-0025** (written in Task 9, supersedes ADR-0023). The rationale — build-vs-buy never performed, the Mongo provider existing, the one-store violation the Redis lock introduced — lives in that ADR.

## Global Constraints

- **Branches from `main` AFTER PR #16 merges.** PR #16 ships the current `RedisEntityLock` + observability; this plan removes the former. Do not start against the pre-merge branch.
- **Build/test with `dotnet test Shokunin.sln -maxcpucount:1`** — the flag is mandatory (CLAUDE.md: MSBuild per-project parallelism flakes the Mongo/ephemeral fixtures otherwise).
- **`global.json` pins SDK 10.0.102.**
- **The engine (`Shokunin.Workflows`) and `Shokunin.Statecharts` stay infra-agnostic.** No `DistributedLock`/`Medallion`/`Npgsql`/`MongoDB.Driver` reference may enter `engine/src/Shokunin.Workflows` or `engine/src/Shokunin.Statecharts`. The lock adapters live in their own libraries, chosen at the composition root, never auto-discovered (ADR-0021 philosophy).
- **The `seq` fence is the only correctness backstop.** No task may make correctness depend on the lock. Every lock test asserts observable behavior (mutual exclusion via real handoff, persisted state), never internal counters (repo discipline).
- **Package IDs are exact:** `DistributedLock.Core`, `DistributedLock.Postgres`, `DistributedLock.MongoDB` (NOT `DistributedLock.Mongo`, which is a different third-party package). Medallion types live in namespace `Medallion.Threading`.
- **Sub-packages are versioned INDEPENDENTLY, not as a shared 2.x** (the umbrella `DistributedLock` meta-package is 2.x; the providers are their own 1.x lines). At authoring time: `DistributedLock.Core` 1.0.9, `DistributedLock.Postgres` 1.3.1, `DistributedLock.MongoDB` 1.0.2 — confirm latest at build time and pin each to its own version.
- **`DistributedLock.MongoDB` requires `MongoDB.Driver >= 3.9.0`.** The repo pins `MongoDB.Driver 3.4.0` centrally (6 projects incl. production `Shokunin.Persistence.Mongo`) with a load-bearing `Snappier 1.3.1` security pin. Task 0 bumps the driver and is a hard gate: no other task runs until it is green.
- **Naming collision:** `IDistributedLockProvider` exists in BOTH `Medallion.Threading` and `WorkflowCore.Interface`. In any file that touches both, alias Medallion's: `using MedallionLockProvider = Medallion.Threading.IDistributedLockProvider;`.

---

## Natural delivery seam

Tasks 1–4 + 8–9 (reshape the port, adopt DistributedLock for the **entity** lock, delete Redis, ADR) are the direct replacement and ship working software on their own. Tasks 5–7 (the **workflow-core host** lock on the same substrate) are additive. If delivery needs splitting, cut between Task 4 and Task 5 — but the whole is one plan because "same store for both locks" is one decision.

---

### Task 0: Bump MongoDB.Driver to DistributedLock.MongoDB's floor (HARD GATE)

`DistributedLock.MongoDB` requires `MongoDB.Driver >= 3.9.0`; the repo pins `3.4.0`. Nothing else in this plan can restore until this lands, and it touches production persistence + a security pin — so it is its own gated task, verified before Task 1.

**Files:**
- Modify: `Directory.Packages.props` (`MongoDB.Driver` 3.4.0 → 3.9.0; re-verify the `Snappier` pin)

**Interfaces:**
- Produces: `MongoDB.Driver 3.9.0` centrally, all Mongo suites green, Snappier security posture intact.

- [ ] **Step 1: Bump the pin.** In `Directory.Packages.props` change `<PackageVersion Include="MongoDB.Driver" Version="3.4.0" />` to `Version="3.9.0"`.

- [ ] **Step 2: Reconcile the Snappier security pin.** After restore, run `dotnet list <a Mongo project>.csproj package --include-transitive | grep -i snappier` and confirm the effective Snappier is `>= 1.3.1` (the patched version for GHSA-pggp-6c3x-2xmx). If `MongoDB.Driver 3.9.0` pulls a Snappier newer than the `1.3.1` pin, RAISE the pin to that version (still patched); never let it drop below 1.3.1. Update the pin's comment if the version changes.

- [ ] **Step 3: Run every Mongo-touching suite** — the real gate. Run: `dotnet test Shokunin.sln -maxcpucount:1` (or minimally the Mongo projects: `Shokunin.Persistence.Mongo.Tests`, `Shokunin.Statecharts.Durable.Tests`, and the service integration tests). Expected: PASS. The custom `JObject` Bson serializer (ADR-0006) and the fan-out `ObjectSerializer` allow-list (ADR-0013) are the sensitive surfaces — if any Mongo persistence/serialization test fails under 3.9.0, STOP and report BLOCKED with the failure; do not paper over it.

- [ ] **Step 4: Commit.** `git add -A && git commit -m "build(deps): bump MongoDB.Driver 3.4.0->3.9.0 for DistributedLock.MongoDB (Snappier pin held)"`

---

### Task 1: Packages and empty adapter projects

**Files:**
- Modify: `Directory.Packages.props`
- Create: `engine/src/Shokunin.Locking/Shokunin.Locking.csproj`
- Create: `engine/src/Shokunin.Locking.Postgres/Shokunin.Locking.Postgres.csproj`
- Create: `engine/src/Shokunin.Locking.Mongo/Shokunin.Locking.Mongo.csproj`
- Modify: `Shokunin.sln`

**Interfaces:**
- Produces: three new assemblies. `Shokunin.Locking` references `DistributedLock.Core`, `Shokunin.Statecharts` (for `IEntityLock`), and `WorkflowCore` (for its `IDistributedLockProvider`). `Shokunin.Locking.Postgres` references `Shokunin.Locking` + `DistributedLock.Postgres`. `Shokunin.Locking.Mongo` references `Shokunin.Locking` + `DistributedLock.MongoDB` + `MongoDB.Driver`.

- [ ] **Step 1: Add package versions** to `Directory.Packages.props` under the `<!-- Library -->` group (each provider is independently versioned — confirm latest at build time):

```xml
<PackageVersion Include="DistributedLock.Core" Version="1.0.9" />
<PackageVersion Include="DistributedLock.Postgres" Version="1.3.1" />
<PackageVersion Include="DistributedLock.MongoDB" Version="1.0.2" />
```

> Depends on Task 0 having already bumped `MongoDB.Driver` to `>= 3.9.0`; without it, adding `DistributedLock.MongoDB` fails restore.

- [ ] **Step 2: Create the three csproj files.** Each targets `net10.0`, `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>` to match the repo. `Shokunin.Locking.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="DistributedLock.Core" />
    <PackageReference Include="WorkflowCore" />
    <ProjectReference Include="../Shokunin.Statecharts/Shokunin.Statecharts.csproj" />
  </ItemGroup>
</Project>
```

`Shokunin.Locking.Postgres.csproj` references `DistributedLock.Postgres` + the `Shokunin.Locking` project. `Shokunin.Locking.Mongo.csproj` references `DistributedLock.MongoDB` + `MongoDB.Driver` + the `Shokunin.Locking` project.

- [ ] **Step 3: Add the three projects to the solution** (`dotnet sln Shokunin.sln add engine/src/Shokunin.Locking/... ` for each — recall the SDK is pinned to 10.0.102 precisely because a different default has a `dotnet sln add` bug).

- [ ] **Step 4: Build.** Run: `dotnet build Shokunin.sln`. Expected: PASS — three empty projects compile, nothing consumes them yet.

- [ ] **Step 5: Commit.** `git add -A && git commit -m "build(locking): scaffold DistributedLock adapter projects"`

---

### Task 2: Reshape the `IEntityLock` port — drop `ttl`

The lease/expiry model is now provider-managed (Medallion auto-extends held locks; Postgres advisory locks have no TTL). A per-call `ttl` is meaningless across providers, so it leaves the signature. This is a breaking change with exactly two implementors (`RedisEntityLock`, deleted in Task 8; `InMemoryEntityLock`, a test double) and one production caller (`StatechartDispatcher`).

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Locking/IEntityLock.cs`
- Modify: `engine/src/Shokunin.Statecharts/Locking/IEntityLockHandle.cs` (generalize the Redis-specific doc)
- Modify: `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs` (the one call site)
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/InMemoryEntityLock.cs` (the test double)

**Interfaces:**
- Produces: `Task<IEntityLockHandle> IEntityLock.Acquire(string key, TimeSpan wait, CancellationToken ct)` (was `(string key, TimeSpan ttl, TimeSpan wait, CancellationToken ct)`).

- [ ] **Step 1: Change the interface.** New signature and doc:

```csharp
/// <summary>
/// Acquires the lock for <paramref name="key"/>, waiting up to <paramref name="wait"/> for a current
/// holder to release. Throws <see cref="TimeoutException"/> if the wait elapses without acquiring.
/// Lease lifetime and expiry are managed by the underlying provider (auto-extended while held); a
/// crashed holder's lease is reclaimed by the provider's own mechanism. Mutual exclusion only, NOT
/// fencing tokens — correctness in the statechart runtime rests on the <c>seq</c> fence, never here.
/// </summary>
Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct);
```

- [ ] **Step 2: Update `StatechartDispatcher.Dispatch`.** Change the acquire call from `Acquire(key, ttl: TimeSpan.FromSeconds(30), wait: TimeSpan.FromSeconds(30), CancellationToken.None)` to `Acquire(key, wait: TimeSpan.FromSeconds(30), CancellationToken.None)`.

- [ ] **Step 3: Update `InMemoryEntityLock`** (test double) to the new signature — drop the `ttl` parameter; its semaphore-based body ignores it already.

- [ ] **Step 4: Generalize `IEntityLockHandle` doc** — remove the Redis compare-and-delete specifics; state simply "Disposing releases the lock; releasing a lease this handle no longer owns is a harmless no-op (the provider guarantees a handle only releases its own lease)."

- [ ] **Step 5: Build + run the statechart durable suite.** Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests/Shokunin.Statecharts.Durable.Tests.csproj -maxcpucount:1`. Expected: FAIL to compile in the tests that call `AddRedisEntityLock` (still present, still on the old signature via `RedisEntityLock`) — that is expected and fixed in Task 8. The tests using `InMemoryEntityLock` must compile. If you cannot get a clean partial build, temporarily leave `RedisEntityLock` compiling by adding a `ttl`-less overload; it is deleted in Task 8 regardless.

- [ ] **Step 6: Commit.** `git add -A && git commit -m "refactor(statecharts): drop provider-meaningless ttl from IEntityLock"`

---

### Task 3: `DistributedLockEntityLock` adapter (provider-agnostic)

**Files:**
- Create: `engine/src/Shokunin.Locking/DistributedLockEntityLock.cs`
- Create: `engine/tests/Shokunin.Locking.Tests/Shokunin.Locking.Tests.csproj` (references `Shokunin.Locking`, `DistributedLock.Core`, xUnit, FluentAssertions)
- Create: `engine/tests/Shokunin.Locking.Tests/DistributedLockEntityLockTests.cs`

**Interfaces:**
- Consumes: `Medallion.Threading.IDistributedLockProvider.CreateLock(string name)` → `IDistributedLock`; `IDistributedLock.AcquireAsync(TimeSpan? timeout, CancellationToken)` → `ValueTask<IDistributedSynchronizationHandle>` (throws `TimeoutException` on failure).
- Produces: `DistributedLockEntityLock : IEntityLock`, constructed with a `Medallion.Threading.IDistributedLockProvider`.

- [ ] **Step 1: Write the failing test** — the adapter delegates to the Medallion provider and wraps the handle. Use a hand fake provider so this is pure adapter logic, no infra:

```csharp
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Medallion.Threading;
using Shokunin.Locking;
using Shokunin.Statecharts.Locking;
using Xunit;

public class DistributedLockEntityLockTests
{
    // Minimal fakes over Medallion's abstractions — verify the adapter calls CreateLock(key),
    // AcquireAsync(wait), and that disposing the returned IEntityLockHandle disposes the inner handle.
    private sealed class FakeHandle : IDistributedSynchronizationHandle
    {
        public bool Disposed;
        public CancellationToken HandleLostToken => CancellationToken.None;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLock : IDistributedLock
    {
        private readonly FakeHandle _handle;
        public FakeLock(FakeHandle h) => _handle = h;
        public string Name => "x";
        public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
            => ValueTask.FromResult<IDistributedSynchronizationHandle>(_handle);
        // Other IDistributedLock members throw NotImplementedException — unused by the adapter.
        public IDistributedSynchronizationHandle Acquire(TimeSpan? t = null, CancellationToken c = default) => throw new NotImplementedException();
        public IDistributedSynchronizationHandle? TryAcquire(TimeSpan t = default, CancellationToken c = default) => throw new NotImplementedException();
        public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan t = default, CancellationToken c = default) => throw new NotImplementedException();
    }

    private sealed class FakeProvider : IDistributedLockProvider
    {
        public FakeLock Lock = new(new FakeHandle());
        public string? LastName;
        public IDistributedLock CreateLock(string name) { LastName = name; return Lock; }
    }

    [Fact]
    public async Task Acquire_creates_the_lock_by_key_and_disposing_releases_the_inner_handle()
    {
        var provider = new FakeProvider();
        var entityLock = new DistributedLockEntityLock(provider);

        var handle = await entityLock.Acquire("feature:f1", TimeSpan.FromSeconds(5), CancellationToken.None);
        provider.LastName.Should().Be("feature:f1");

        await handle.DisposeAsync();
        ((FakeHandle)provider.Lock.AcquireAsync().Result).Disposed.Should().BeTrue();
    }
}
```

> Verify `IDistributedLock` / `IDistributedSynchronizationHandle` member signatures against the installed `DistributedLock.Core` version and adjust the fakes if the interface differs; the adapter (Step 3) only uses `CreateLock` + `AcquireAsync` + handle `DisposeAsync`.

- [ ] **Step 2: Run it, watch it fail** — `DistributedLockEntityLock` does not exist. Run: `dotnet test engine/tests/Shokunin.Locking.Tests -maxcpucount:1`. Expected: compile failure (type missing).

- [ ] **Step 3: Implement the adapter:**

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Medallion.Threading;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking;

/// <summary>
/// Adapts Medallion's <see cref="IDistributedLockProvider"/> to the statechart <see cref="IEntityLock"/>
/// port. Provider-agnostic: the concrete store (Postgres advisory, MongoDB) is chosen at the composition
/// root (ADR-0025). Lease lifetime/expiry/auto-extension is the provider's concern; the seq fence stays
/// the correctness backstop.
/// </summary>
public sealed class DistributedLockEntityLock : IEntityLock
{
    private readonly IDistributedLockProvider _provider;
    public DistributedLockEntityLock(IDistributedLockProvider provider) => _provider = provider;

    public async Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct)
    {
        // AcquireAsync throws TimeoutException if `wait` elapses without acquiring — matching the port.
        var handle = await _provider.CreateLock(key).AcquireAsync(wait, ct).ConfigureAwait(false);
        return new Handle(handle);
    }

    private sealed class Handle : IEntityLockHandle
    {
        private readonly IDistributedSynchronizationHandle _inner;
        public Handle(IDistributedSynchronizationHandle inner) => _inner = inner;
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
```

- [ ] **Step 4: Run the test, watch it pass.** Run: `dotnet test engine/tests/Shokunin.Locking.Tests -maxcpucount:1`. Expected: PASS.

- [ ] **Step 5: Commit.** `git add -A && git commit -m "feat(locking): DistributedLockEntityLock adapter over Medallion provider"`

---

### Task 4: Postgres registration + real mutual-exclusion proof

**Files:**
- Create: `engine/src/Shokunin.Locking.Postgres/PostgresLockingRegistration.cs`
- Create: `engine/tests/Shokunin.Locking.Postgres.Tests/Shokunin.Locking.Postgres.Tests.csproj` (references `Shokunin.Locking.Postgres`, Testcontainers.PostgreSql, xUnit, FluentAssertions)
- Create: `engine/tests/Shokunin.Locking.Postgres.Tests/PostgresEntityLockTests.cs`

**Interfaces:**
- Produces: `IServiceCollection AddPostgresLocking(this IServiceCollection services, string connectionString)` — registers the Medallion Postgres provider as a singleton `Medallion.Threading.IDistributedLockProvider`, and `DistributedLockEntityLock` as `IEntityLock`. (The workflow-core host lock is added to this same method in Task 6.)

- [ ] **Step 1: Write the failing test** — a real Testcontainers Postgres, two `IEntityLock` instances over the same connection string, prove the second blocks until the first releases (observable mutual exclusion, not a counter):

```csharp
[Fact]
public async Task Second_acquire_of_the_same_key_blocks_until_the_first_releases()
{
    // container: Testcontainers.PostgreSql, mirroring PostgresFixture usage elsewhere.
    var services = new ServiceCollection().AddPostgresLocking(_connectionString);
    using var provider = services.BuildServiceProvider();
    var lockA = provider.GetRequiredService<IEntityLock>();

    await using var held = await lockA.Acquire("feature:f1", TimeSpan.FromSeconds(5), default);

    // A second acquire with a short wait must TIME OUT while the first is held.
    var act = async () => await lockA.Acquire("feature:f1", TimeSpan.FromMilliseconds(300), default);
    await act.Should().ThrowAsync<TimeoutException>();

    // After releasing, the key is immediately re-acquirable.
    await held.DisposeAsync();
    await using var reacquired = await lockA.Acquire("feature:f1", TimeSpan.FromSeconds(5), default);
    reacquired.Should().NotBeNull();
}

[Fact]
public async Task Different_keys_do_not_contend()
{
    var services = new ServiceCollection().AddPostgresLocking(_connectionString);
    using var provider = services.BuildServiceProvider();
    var l = provider.GetRequiredService<IEntityLock>();
    await using var a = await l.Acquire("feature:a", TimeSpan.FromSeconds(5), default);
    await using var b = await l.Acquire("feature:b", TimeSpan.FromMilliseconds(300), default); // must NOT throw
    b.Should().NotBeNull();
}
```

- [ ] **Step 2: Run, watch fail** — `AddPostgresLocking` does not exist. Expected: compile failure.

- [ ] **Step 3: Implement the registration:**

```csharp
using Medallion.Threading;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Locking;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking.Postgres;

public static class PostgresLockingRegistration
{
    /// <summary>
    /// Wires the deployment's lock substrate to the SAME Postgres the data lives in (ADR-0021/0025):
    /// Postgres advisory locks via Medallion, backing the statechart per-entity <see cref="IEntityLock"/>.
    /// Task 6 extends this to also back workflow-core's host-level lock. Chosen at the composition root,
    /// never auto-discovered.
    /// </summary>
    public static IServiceCollection AddPostgresLocking(this IServiceCollection services, string connectionString)
    {
        // Medallion multiplexes connections under the hood when given a connection string (its docs'
        // preferred mode). Singleton: the provider is thread-safe and stateless per acquisition.
        services.AddSingleton<IDistributedLockProvider>(
            _ => new PostgresDistributedSynchronizationProvider(connectionString));
        services.AddSingleton<IEntityLock, DistributedLockEntityLock>();
        return services;
    }
}
```

- [ ] **Step 4: Run, watch pass.** Run: `dotnet test engine/tests/Shokunin.Locking.Postgres.Tests -maxcpucount:1`. Expected: PASS (real advisory-lock mutual exclusion).

- [ ] **Step 5: Commit.** `git add -A && git commit -m "feat(locking): AddPostgresLocking — advisory-lock IEntityLock on the data store"`

---

### Task 5: `WorkflowCoreDistributedLockProvider` adapter (host lock)

workflow-core's lock interface is un-scoped: `AcquireLock` returns a bool and the lease is released later by id, so the adapter holds handles in a map keyed by lock id. Medallion auto-extends held locks, so the manual renewal loop the old planning spike needed is gone.

**Files:**
- Create: `engine/src/Shokunin.Locking/WorkflowCoreDistributedLockProvider.cs`
- Create: `engine/tests/Shokunin.Locking.Tests/WorkflowCoreDistributedLockProviderTests.cs`

**Interfaces:**
- Consumes: `Medallion.Threading.IDistributedLockProvider`; `IDistributedLock.TryAcquireAsync(TimeSpan, CancellationToken)` → `ValueTask<IDistributedSynchronizationHandle?>` (null when not acquired).
- Produces: `WorkflowCoreDistributedLockProvider : WorkflowCore.Interface.IDistributedLockProvider` — `Task<bool> AcquireLock(string, CancellationToken)`, `Task ReleaseLock(string)`, `Task Start()`, `Task Stop()`.

> **VERIFY** workflow-core 3.14.0's `IDistributedLockProvider` member signatures before implementing (the four members above are from the planning-repo spike; confirm against the installed package). If they differ, match the installed contract.

- [ ] **Step 1: Write the failing test** — with the same `FakeProvider`/`FakeLock` fakes from Task 3 (extended so `TryAcquireAsync` returns null when the key is already held), prove `AcquireLock` returns true then false-while-held, and `ReleaseLock` frees it:

```csharp
[Fact]
public async Task AcquireLock_is_true_once_then_false_while_held_then_reusable_after_release()
{
    var provider = new StubProvider();          // in-memory: one holder per name at a time
    var wf = new WorkflowCoreDistributedLockProvider(provider);

    (await wf.AcquireLock("wf-1", default)).Should().BeTrue();
    (await wf.AcquireLock("wf-1", default)).Should().BeFalse();   // already held by this provider
    await wf.ReleaseLock("wf-1");
    (await wf.AcquireLock("wf-1", default)).Should().BeTrue();    // reusable after release
}
```

- [ ] **Step 2: Run, watch fail** — type missing.

- [ ] **Step 3: Implement:**

```csharp
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MedallionLockProvider = Medallion.Threading.IDistributedLockProvider;
using Medallion.Threading;
using WorkflowCore.Interface;

namespace Shokunin.Locking;

/// <summary>
/// Backs workflow-core's host-level <see cref="IDistributedLockProvider"/> with the SAME Medallion
/// provider (hence the same store) as the statechart per-entity lock (ADR-0025). Non-blocking try
/// (TimeSpan.Zero): workflow-core polls, so a held instance simply reports "not mine right now".
/// Medallion auto-extends held locks, so no renewal loop is needed here.
/// </summary>
public sealed class WorkflowCoreDistributedLockProvider : IDistributedLockProvider
{
    private readonly MedallionLockProvider _provider;
    private readonly ConcurrentDictionary<string, IDistributedSynchronizationHandle> _held = new();

    public WorkflowCoreDistributedLockProvider(MedallionLockProvider provider) => _provider = provider;

    public async Task<bool> AcquireLock(string Id, CancellationToken cancellationToken)
    {
        var handle = await _provider.CreateLock(Id).TryAcquireAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        if (handle is null) return false;
        if (_held.TryAdd(Id, handle)) return true;
        await handle.DisposeAsync().ConfigureAwait(false); // lost a race with ourselves; release
        return false;
    }

    public async Task ReleaseLock(string Id)
    {
        if (_held.TryRemove(Id, out var handle)) await handle.DisposeAsync().ConfigureAwait(false);
    }

    public Task Start() => Task.CompletedTask;
    public Task Stop() => Task.CompletedTask;
}
```

- [ ] **Step 4: Run, watch pass.**

- [ ] **Step 5: Commit.** `git add -A && git commit -m "feat(locking): WorkflowCoreDistributedLockProvider over the shared Medallion provider"`

---

### Task 6: Wire the workflow-core lock into the Postgres registration + prove roundtrip

**Files:**
- Modify: `engine/src/Shokunin.Locking.Postgres/PostgresLockingRegistration.cs`
- Modify: `engine/tests/Shokunin.Locking.Postgres.Tests/PostgresEntityLockTests.cs` (add a workflow-lock roundtrip fact)

**Interfaces:**
- Produces: `AddPostgresLocking` now ALSO registers `WorkflowCoreDistributedLockProvider` as `WorkflowCore.Interface.IDistributedLockProvider` (workflow-core resolves this from DI and uses it instead of its default single-node lock).

- [ ] **Step 1: Write the failing test** — the registered workflow-core provider mutually excludes on the real store:

```csharp
[Fact]
public async Task Workflow_host_lock_uses_the_same_store_and_mutually_excludes()
{
    var services = new ServiceCollection().AddPostgresLocking(_connectionString);
    using var sp = services.BuildServiceProvider();
    var wf = sp.GetRequiredService<WorkflowCore.Interface.IDistributedLockProvider>();

    (await wf.AcquireLock("instance-1", default)).Should().BeTrue();
    (await wf.AcquireLock("instance-1", default)).Should().BeFalse();
    await wf.ReleaseLock("instance-1");
    (await wf.AcquireLock("instance-1", default)).Should().BeTrue();
}
```

- [ ] **Step 2: Run, watch fail** — `WorkflowCore.Interface.IDistributedLockProvider` not registered (resolve throws).

- [ ] **Step 3: Add the registration line** to `AddPostgresLocking`, before `return`:

```csharp
services.AddSingleton<WorkflowCore.Interface.IDistributedLockProvider>(
    sp => new WorkflowCoreDistributedLockProvider(sp.GetRequiredService<Medallion.Threading.IDistributedLockProvider>()));
```

- [ ] **Step 4: Run, watch pass.**

- [ ] **Step 5: Commit.** `git add -A && git commit -m "feat(locking): back workflow-core host lock with the shared Postgres substrate"`

---

### Task 7: Mongo registration (both locks, one store)

**Files:**
- Create: `engine/src/Shokunin.Locking.Mongo/MongoLockingRegistration.cs`
- Create: `engine/tests/Shokunin.Locking.Mongo.Tests/Shokunin.Locking.Mongo.Tests.csproj` (references `Shokunin.Locking.Mongo`, EphemeralMongo, xUnit, FluentAssertions; ship an `xunit.runner.json` serializing collections, per CLAUDE.md's Mongo-fixture rule)
- Create: `engine/tests/Shokunin.Locking.Mongo.Tests/MongoLockingTests.cs`

**Interfaces:**
- Produces: `IServiceCollection AddMongoLocking(this IServiceCollection services, string connectionString, string databaseName)` — registers a `MongoDistributedSynchronizationProvider` over an `IMongoDatabase` built from the args, plus both adapters (mirrors Task 4 + Task 6 for Mongo).

- [ ] **Step 1: Write the failing tests** — mirror Task 4's mutual-exclusion + different-keys facts AND Task 6's workflow-lock roundtrip, against EphemeralMongo. (Same assertions, Mongo substrate.)

- [ ] **Step 2: Run, watch fail** — `AddMongoLocking` missing.

- [ ] **Step 3: Implement:**

```csharp
using Medallion.Threading;
using Medallion.Threading.MongoDB;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Locking;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking.Mongo;

public static class MongoLockingRegistration
{
    public static IServiceCollection AddMongoLocking(
        this IServiceCollection services, string connectionString, string databaseName)
    {
        services.AddSingleton<IDistributedLockProvider>(_ =>
        {
            var database = new MongoClient(connectionString).GetDatabase(databaseName);
            return new MongoDistributedSynchronizationProvider(database);
        });
        services.AddSingleton<IEntityLock, DistributedLockEntityLock>();
        services.AddSingleton<WorkflowCore.Interface.IDistributedLockProvider>(
            sp => new WorkflowCoreDistributedLockProvider(sp.GetRequiredService<IDistributedLockProvider>()));
        return services;
    }
}
```

> Verify `MongoDistributedSynchronizationProvider`'s constructor and namespace (`Medallion.Threading.MongoDB`) against the installed `DistributedLock.MongoDB` package; the docs show `new MongoDistributedSynchronizationProvider(database)`. Reuse the deployment's existing `IMongoDatabase` if one is already registered (avoid a second `MongoClient`); this default builds its own for adapter self-containment.

- [ ] **Step 4: Run, watch pass.**

- [ ] **Step 5: Commit.** `git add -A && git commit -m "feat(locking): AddMongoLocking — both locks on the Mongo data store"`

---

### Task 8: Migrate durable tests off Redis; delete the Redis lock

**Files:**
- Modify: the durable test harnesses calling `AddRedisEntityLock` — `DispatcherLifecycleTests.cs`, `DoubleLaunchSerializeTests.cs`, `OffStackDispatchInvariantTests.cs`, `StaleEnterStateReadTests.cs`, `TransparentSerializeTests.cs`, plus any `RedisFixture` usage in the durable project.
- Delete: `engine/src/Shokunin.Statecharts.Redis/` (project, `RedisEntityLock.cs`, `RedisLockRegistration.cs`)
- Delete: `engine/tests/Shokunin.Statecharts.Redis.Tests/` (project + `RedisEntityLockTests.cs` + `RedisFixture.cs`)
- Modify: `Shokunin.sln` (remove the two projects)
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/*.csproj` (drop the `Shokunin.Statecharts.Redis` project reference; add `Shokunin.Locking.Postgres`)

**Interfaces:**
- Consumes: `AddPostgresLocking` (Task 4). Tests that specifically exercise real lock DISTRIBUTION switch to it against their existing `PostgresFixture` connection; tests where the lock is incidental keep `InMemoryEntityLock`.

- [ ] **Step 1:** In each of the five harnesses, replace `services.AddRedisEntityLock(redisConnectionString)` with `services.AddPostgresLocking(connectionString)` (reuse the test's existing `PostgresFixture` connection string — these projects already run real Postgres). Remove `RedisFixture` construction and any `redisConnectionString` plumbing.

- [ ] **Step 2:** Delete the two Redis projects and remove them from `Shokunin.sln` and from the durable test project references.

- [ ] **Step 3: Run the full durable suite.** Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests/Shokunin.Statecharts.Durable.Tests.csproj -maxcpucount:1`. Expected: PASS — the same concurrency/serialization behavior (`TransparentSerializeTests`, `StaleEnterStateReadTests`, `DoubleLaunchSerializeTests`, `OffStackDispatchInvariantTests`, `DispatcherLifecycleTests`) now proven over the Postgres advisory lock instead of Redis. If `StaleEnterStateReadTests` (the real (a) proof) or `TransparentSerializeTests` (the transparency proof) regress, the substrate swap changed observable serialization — stop and investigate before proceeding.

- [ ] **Step 4: Commit.** `git add -A && git commit -m "refactor(locking): move durable tests to Postgres lock; delete hand-rolled Redis lock"`

---

### Task 9: ADR-0025 + remove Redis packages + full green

**Files:**
- Create: `docs/adr/0025-distributed-lock-adoption-unified-substrate.md`
- Modify: `docs/adr/0023-per-entity-distributed-lock.md` (Status: superseded by ADR-0025, one-line pointer)
- Modify: `Directory.Packages.props` (remove `StackExchange.Redis`, `Testcontainers.Redis` if now unused; confirm via grep)
- Modify: `NOTES.md` (host-wiring: `AddPostgresLocking` / `AddMongoLocking` replace `AddRedisEntityLock`)

- [ ] **Step 1: Write ADR-0025** (Nygard format, US English, one line per paragraph, Mermaid for any diagram). It records: the build-vs-buy that ADR-0023 never performed; that DistributedLock has a Mongo provider (the fact that collapsed the last objection); the unified substrate decision (per-entity lock AND workflow-core host lock on the deployment's own store, Postgres advisory or Mongo, Redis removed); the `ttl`-dropped port reconciliation and why (provider-managed lease + auto-extension); that the `seq` fence remains the sole correctness backstop (unchanged from ADR-0023); and the load-bearing caveat that this rests on Medallion's providers. Mark it superseding ADR-0023.

- [ ] **Step 2: Update ADR-0023 status** to `superseded by ADR-0025` with a one-line pointer.

- [ ] **Step 3: Remove now-unused packages.** Run `git grep -n "StackExchange.Redis\|Testcontainers.Redis"` — if zero hits outside `Directory.Packages.props`, remove both `<PackageVersion>` lines. If any hit remains, leave them and note why.

- [ ] **Step 4: Update NOTES.md** host-wiring section to reference the new registration methods.

- [ ] **Step 5: Full solution green.** Run: `dotnet test Shokunin.sln -maxcpucount:1`. Expected: PASS, every project. Confirm the grep gate from ADR-0021 style: `git grep -nE "Medallion|DistributedLock|Npgsql|MongoDB\.Driver" -- engine/src/Shokunin.Workflows engine/src/Shokunin.Statecharts` returns ZERO hits (the engine and statechart cores stayed infra-agnostic; the adapters carry all of it).

- [ ] **Step 6: Commit.** `git add -A && git commit -m "docs(locking): ADR-0025 unified DistributedLock substrate; remove Redis"`

---

## Self-Review notes

- **Coverage:** entity lock swap (Tasks 2–4, 8), workflow-core host lock on same store (Tasks 5–7), Redis removal (Task 8), port reconciliation (Task 2), decision record (Task 9). The "same store for both locks" requirement is Tasks 6 + 7.
- **Type consistency:** `IEntityLock.Acquire(key, wait, ct)` is used identically in Tasks 2/3/4. `Medallion.Threading.IDistributedLockProvider` vs `WorkflowCore.Interface.IDistributedLockProvider` are always disambiguated (alias in Task 5). `AddPostgresLocking`/`AddMongoLocking` register the same trio of services.
- **Two VERIFY points** left deliberately (they depend on installed package versions, not on design): Medallion's `IDistributedLock`/handle member signatures (Task 3) and workflow-core's `IDistributedLockProvider` signature (Task 5). These are version-facts to confirm at implementation time, not open design questions.
