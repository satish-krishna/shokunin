# 25. Adopt madelson/DistributedLock as the unified lock substrate; Redis removed, both locks on the deployment's own store

Status: accepted

Supersedes ADR-0023.

## Context

ADR-0023 shipped `RedisEntityLock`, a hand-rolled single-instance Redis lock behind the `IEntityLock` port, and justified its shape at length (why single-instance over Redlock, why fencing tokens do not come from the lock, why the lock is deliberately not reentrant). What ADR-0023 never did was a build-vs-buy comparison: no evaluation of an existing distributed-locking library appears anywhere in that record. The hand-rolled `SET key token NX PX ttl` plus Lua compare-and-delete is correct, but it is bespoke code this repo now owns and maintains — retry/poll loop, TTL semantics, release safety — for a problem general-purpose libraries already solve.

The reason ADR-0023 reached for Redis at all, rather than the deployment's own data store, was that no evaluated library offered a Postgres- or MongoDB-backed lock at the time of that decision. That premise no longer holds: madelson's `DistributedLock` (the most widely used .NET distributed-locking library) ships `DistributedLock.Postgres` (advisory locks over a connection) and, as of a MongoDB provider now available, `DistributedLock.MongoDB` (locks over a collection in the same database). The MongoDB provider is the fact that collapses the last objection to using the deployment's own store: both of this repo's real backends — Postgres and MongoDB (ADR-0021) — now have a first-party Medallion-maintained lock provider, so there is no longer a reason to run a store-specific lock (Redis) that exists for no other purpose than locking.

Separately, ADR-0022/0023 left workflow-core's own host-level `IDistributedLockProvider` unaddressed — the interface exists in workflow-core's public API but nothing in this codebase implemented or wired it, so a multi-node deployment of the host itself had no cross-process coordination for workflow-core's own instance dispatch. That gap and the Redis-vs-library question turned out to have the same answer: back both locks — the statechart-level per-entity `IEntityLock` and workflow-core's host-level lock — off the same underlying provider, over the same store the deployment already runs.

## Decision

**Adopt madelson/DistributedLock (`DistributedLock.Core`, plus `DistributedLock.Postgres` and `DistributedLock.MongoDB`) as the sole lock substrate, over the deployment's own data store, for BOTH the per-entity `IEntityLock` and workflow-core's host-level `IDistributedLockProvider`. Redis is removed from the architecture entirely.**

```mermaid
flowchart TB
    subgraph Postgres deployment
        PG[(Postgres)]
        PGProv["Medallion IDistributedLockProvider<br/>PostgresDistributedSynchronizationProvider<br/>(one singleton)"]
        PGEntity["IEntityLock<br/>DistributedLockEntityLock"]
        PGHost["WorkflowCore.Interface.IDistributedLockProvider<br/>WorkflowCoreDistributedLockProvider"]
        PGProv --> PGEntity
        PGProv --> PGHost
        PGEntity --> PG
        PGHost --> PG
    end
    subgraph Mongo deployment
        MG[(MongoDB)]
        MGProv["Medallion IDistributedLockProvider<br/>MongoDistributedSynchronizationProvider<br/>(one singleton)"]
        MGEntity["IEntityLock<br/>DistributedLockEntityLock"]
        MGHost["WorkflowCore.Interface.IDistributedLockProvider<br/>WorkflowCoreDistributedLockProvider"]
        MGProv --> MGEntity
        MGProv --> MGHost
        MGEntity --> MG
        MGHost --> MG
    end
```

**One shared Medallion provider singleton per deployment, backing both consumers.** `Shokunin.Locking.Postgres`'s `AddPostgresLocking(connectionString)` registers a single `Medallion.Threading.IDistributedLockProvider` (`PostgresDistributedSynchronizationProvider`, advisory locks over the given connection) and resolves BOTH `IEntityLock` (via the adapter `DistributedLockEntityLock`) and `WorkflowCore.Interface.IDistributedLockProvider` (via `WorkflowCoreDistributedLockProvider`) from that same singleton instance. `Shokunin.Locking.Mongo`'s `AddMongoLocking(connectionString, databaseName)` does the identical wiring over `MongoDistributedSynchronizationProvider`. Same store, same provider instance, two consumers — this is what "unified substrate" means concretely: not merely "both use a Medallion-shaped API," but both resolve the same singleton within one deployment's DI container, so there is exactly one place a lock request for a given key can be served from.

**Two adapters bridge Medallion's API to this codebase's two distinct lock-consumer shapes, because they are genuinely different contracts.** `DistributedLockEntityLock` (`engine/src/Shokunin.Locking/DistributedLockEntityLock.cs`) implements the statechart `IEntityLock` port: `Acquire(key, wait, ct)` calls Medallion's `CreateLock(key).AcquireAsync(wait, ct)`, which throws `TimeoutException` on a wait that elapses — matching the port's existing contract from ADR-0023 exactly, so `StatechartDispatcher` did not change. `WorkflowCoreDistributedLockProvider` (`engine/src/Shokunin.Locking/WorkflowCoreDistributedLockProvider.cs`) implements workflow-core's own `IDistributedLockProvider`, whose `AcquireLock`/`ReleaseLock` contract is non-blocking-try-and-poll (workflow-core calls `AcquireLock` repeatedly itself rather than waiting), so the adapter calls `TryAcquireAsync(TimeSpan.Zero, ct)` and tracks the returned handle in a `ConcurrentDictionary<string, IDistributedSynchronizationHandle>` keyed by workflow-core's lock id, so a later `ReleaseLock` call can find and dispose the right handle. Both adapters sit over the exact same `Medallion.Threading.IDistributedLockProvider` type — the only difference is which of Medallion's two acquisition APIs (blocking-with-timeout vs. non-blocking-try) matches the caller's existing contract.

**The `ttl` parameter is dropped from `IEntityLock.Acquire` — a port reconciliation, not a behavior change.** ADR-0023's `RedisEntityLock` needed an explicit `ttl` because Redis has no native notion of "this lock belongs to a still-alive process" — the caller had to pick a lease duration and hope the transition finished inside it. Medallion's providers do not work that way: Postgres advisory locks are held for the life of the underlying database connection/session (no TTL concept at all — the lock is released when the session ends or `DisposeAsync` runs, whichever first), and Medallion's own `IDistributedLock.AcquireAsync` auto-extends a held lock's underlying keepalive for as long as the caller holds the handle, for providers where that matters. A `ttl` parameter threaded through the port down to a provider that has no TTL concept (Postgres advisory) or manages it invisibly (Medallion's keepalive) was meaningless plumbing, not a real knob — so `IEntityLock.Acquire` now takes only `(key, wait, ct)`. Lease lifetime, expiry, and any renewal are entirely the provider's concern now, never the caller's.

**The `seq` fence remains the sole correctness backstop — unchanged from ADR-0023.** This ADR is a substrate and transparency change, not a correctness change. ADR-0023 was explicit that the lock's job is narrower than correctness: `EntityInstance.Seq`, checked atomically in `SaveWithLog`'s conditional write, is what actually prevents a torn write or a lost update; the lock's job is to turn "the loser's write is correctly rejected but its event is silently dropped" into "the loser waits, then re-applies onto the winner's new state." That division of labor does not change here. If either Medallion provider misbehaved in some way this design does not anticipate (a split-brain acquisition, a provider bug), the outcome is still bounded exactly as ADR-0023 described: the loser's `SaveWithLog` throws `ConcurrencyException`, its `TransitionWorkflow` instance terminates, and the failure mode degrades to "not transparent," never to "not correct."

**The enabling dependency cost.** `DistributedLock.MongoDB`'s floor requires `MongoDB.Driver >= 3.9.0`; this repo was pinned to `3.4.0`, so `Directory.Packages.props` bumps it to `3.9.0`. The existing `Snappier` 1.3.1 security pin (GHSA-pggp-6c3x-2xmx, consumed transitively via `MongoDB.Driver` → `MongoDB.Bson`) was re-verified to still hold at the bumped `MongoDB.Driver` version — the pinned `Snappier` version remains at least as new as what `3.9.0` brings in transitively, so the advisory fix is not regressed by the bump.

**Redis is removed from the architecture entirely, on both deployments.** `Shokunin.Statecharts.Redis` and `Shokunin.Statecharts.Redis.Tests` are deleted (`RedisEntityLock`, `RedisLockRegistration`, their fixtures and tests). `StackExchange.Redis` and `Testcontainers.Redis` are dropped from `Directory.Packages.props`. This closes the operational-dependency gap ADR-0023's own "Consequences" section named as a cost ("a new operational dependency (Redis) on the critical path of every single-entity dispatch") — and it is also what finally makes ADR-0021's "one store for all data" hold on every deployment without an asterisk: before this change, a Postgres or Mongo deployment still ran Redis for locking alone, a second store whose only job was coordination metadata. Now the per-entity lock, workflow-core's host lock, and all workflow/entity data live in the one store the deployment already runs.

## Consequences

Both locks are now backed by a library this codebase does not maintain, over infrastructure the deployment already runs for its data — one fewer bespoke synchronization primitive, one fewer operational dependency, and workflow-core's own multi-node coordination gap (previously entirely unaddressed) is closed for free as part of the same wiring. The five durable test harnesses that exercise real lock distribution (`DispatcherLifecycleTests`, `DoubleLaunchSerializeTests`, `OffStackDispatchInvariantTests`, `StaleEnterStateReadTests`, `TransparentSerializeTests`) moved from `AddRedisEntityLock` + a Redis Testcontainers fixture to `AddPostgresLocking` against their existing `PostgresFixture` connection, and the full durable suite stayed green over the swap — the substrate changed underneath the tests without changing what they prove.

The `ttl` removal from `IEntityLock.Acquire` is a breaking port change: any caller (or test double) still passing a `ttl` argument needed updating. This is deliberate and was a one-time cost, not an ongoing one — the port's shape is now permanently a better match for what all realistic providers actually offer.

The load-bearing caveat: this design rests on Medallion's Postgres and MongoDB providers being present and correct — the acquire/release/auto-extend semantics ADR-0023's own Redis implementation had to hand-roll and reason about explicitly are now trusted to a third-party library instead of this codebase's own code. That is the deliberate trade of build-vs-buy: less bespoke code to maintain, in exchange for depending on an external implementation's correctness for a property (mutual exclusion) that, per the paragraph above, this design was already careful not to make load-bearing for actual correctness — only for transparency and throughput.

What this does NOT do: it does not add fencing tokens, and it does not change where correctness lives. ADR-0023's fencing argument (Kleppmann's critique — a lock without a monotonic token cannot rule out a paused-then-resumed holder) applies to Medallion's providers exactly as it applied to the hand-rolled Redis lock; nothing about switching substrates changes that, because the `seq` fence was never conditioned on which lock implementation sat above it.

## Enforced by

The gates, asserted on observable behavior — mutual exclusion proven against a real backend, never an internal counter — per the repo's standing discipline.

`PostgresEntityLockTests` (`engine/tests/Shokunin.Locking.Postgres.Tests/PostgresEntityLockTests.cs`) proves `AddPostgresLocking` end to end against a real Testcontainers Postgres: a second acquire of a held key times out and succeeds once released, different keys never contend, and `Workflow_host_lock_uses_the_same_store_and_mutually_excludes` resolves workflow-core's `IDistributedLockProvider` from the SAME built `ServiceProvider` and proves it mutually excludes on the same underlying store — the wiring, not just the underlying class.

`MongoLockingTests` (`engine/tests/Shokunin.Locking.Mongo.Tests/MongoLockingTests.cs`) mirrors the same three facts for `AddMongoLocking` against a real ephemeral `mongod`, each test using a fresh Guid-suffixed database name so tests never contend with each other on the shared server.

`WorkflowCoreDistributedLockProviderTests` (`engine/tests/Shokunin.Locking.Tests/WorkflowCoreDistributedLockProviderTests.cs`) and `DistributedLockEntityLockTests` (`engine/tests/Shokunin.Locking.Tests/DistributedLockEntityLockTests.cs`) prove the two adapters' contracts in isolation against fakes over Medallion's abstractions — the non-blocking try-and-track shape for the workflow-core adapter, the blocking-with-timeout shape matching `IEntityLock` for the entity-lock adapter.

The full durable concurrency suite — `DispatcherLifecycleTests`, `DoubleLaunchSerializeTests`, `OffStackDispatchInvariantTests`, `StaleEnterStateReadTests`, `TransparentSerializeTests` (`engine/tests/Shokunin.Statecharts.Durable.Tests/`) — now runs green over `AddPostgresLocking` against a real Postgres advisory lock, having been migrated off `AddRedisEntityLock` and a Redis Testcontainers fixture; these are ADR-0023's original lock-distribution proofs (the epoch-gate closure, off-stack-completion invariant, transparent-serialization proof), re-proven on the new substrate rather than rewritten to assume it.

The ADR-0021 infra-agnostic gate — `git grep -nE "Medallion|DistributedLock|Npgsql|MongoDB\.Driver" -- engine/src/Shokunin.Workflows engine/src/Shokunin.Statecharts` returning zero hits — is the standing proof that this whole substrate lives in the adapter libraries (`Shokunin.Locking`, `Shokunin.Locking.Postgres`, `Shokunin.Locking.Mongo`) and never leaks into the engine or statechart cores, exactly as ADR-0021 required of the persistence adapters.

## Deliberate gaps / deferred

**Renewal beyond Medallion's own auto-extension.** ADR-0023 deferred a heartbeat-renewal mechanism for the entity lock, reasoning that a sub-second synchronous transition run against a 30-second-class hold is not at risk of legitimately outliving its lease. Medallion's providers auto-extend a held lock for as long as the handle is alive, which supersedes that concern for the entity lock; no additional renewal logic is needed or added here.

**A third store-backed provider.** `DistributedLock` ships providers beyond Postgres and MongoDB (SQL Server, Azure, ZooKeeper, and others); none is evaluated or wired here, since this repo's only two real backends are Postgres and MongoDB (ADR-0021). Adding a third backend to this repo would need its own `AddXLocking` following the same shared-singleton pattern established here.
