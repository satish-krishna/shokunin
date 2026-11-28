# Multi-Pod Workflow Queue Provider (MongoDB) — Design Spec

Status: DRAFT for build. Distill into ADR-0033 on acceptance, and amend `docs/orchestration-platform-design.md` §7 and §11 (both currently omit the queue provider entirely).

## 1. The problem this closes

workflow-core distributes work across a host cluster through two pluggable ports: `IDistributedLockProvider` (correctness — stops two pods executing one instance) and `IQueueProvider` (efficiency — hands each runnable instance to one pod instead of every pod). This deployment wires the first (`AddMongoLocking`, ADR-0025) and leaves the second at workflow-core's default `SingleNodeQueueProvider`, whose queue is in-memory *per pod*.

At the deployed topology — MongoDB, minimum five pods, consistent high traffic — `SingleNodeQueueProvider` is correct but predictably wasteful. Every pod runs its own runnable poller, so for each runnable instance all N pods enqueue it into their own in-memory queue, all N attempt the distributed lock, one wins, and N−1 lose. The losing acquisitions are Mongo `findAndModify` writes against the lock collection — the write tier, on the store that is already hot from traffic. This is the contention that was measured under a real five-pod load run, and it is the reason a raw "which store locks fastest" question was aimed at the wrong component: swapping the lock backend makes each *wasted* acquire marginally cheaper; it does not delete the waste. Eliminating the redundant fan-out does.

This is not a Mongo-specific defect. Any multi-pod deployment on `SingleNodeQueueProvider` has the same fan-out, so a Postgres deployment that runs multi-pod inherits it too (see §10, decision D2).

## 2. What a shared queue fixes — and what it does not

State this honestly up front, because the magnitude depends on it and this repo does not build on assumed internals.

A shared, deduplicating queue **eliminates the redundant execution fan-out**: each work item is claimed and executed by exactly one pod, so the N−1 wasted lock acquisitions per item per cycle disappear. That is the expensive, write-tier contention the load run surfaced.

It does **not**, by itself, coordinate the runnable poller. The poller is an `IBackgroundTask` that runs on every pod; with a shared queue it still calls `GetRunnableInstances` on every pod (N× indexed reads remain) and still calls `QueueWork` for everything it finds — but those enqueues now collapse to one queue entry per item (§4), instead of driving N independent executions. Whether the residual N× poller reads are themselves worth attacking is an OPEN question to answer with the same measurement discipline that found the lock contention, not an assumption to bake in now (§10, decision D3). Keeping the per-pod poller in v1 is deliberate: it is the liveness backstop the dedup design relies on (§4.3).

## 3. The contract to build against — decompile-verify first

`IQueueProvider` is a workflow-core interface, so per ADR-0002 the design is verified against the decompiled 3.14.0 source, not assumed. **Task zero of the build** is to confirm, by decompiling `WorkflowCore` 3.14.0 (ilspycmd, as `ScopedWorkflowDataSerialization` and the routing traps already do):

- The exact members of `IQueueProvider` and their signatures (`QueueWork`, `DequeueWork`, `IsDequeueBlocking`, `Start`, `Stop`, `IDisposable`).
- The exact values of the `QueueType` enum. The provider must handle every value the host enqueues; do not assume it is only `Workflow` and `Event`.
- The `DequeueWork` contract when the queue is empty: whether a non-blocking provider returns `null` and the host applies its own poll delay, and how `IsDequeueBlocking` steers the host's consumer loop.
- **Where `QueueWork` is called on the hot path** — specifically whether the executor re-queues an instance directly after a step completes, or whether between-step progression waits for the next poller cycle. This determines both the between-steps latency (§4.3) and how much of the load actually flows through the poller versus direct enqueue, which is the single fact that sizes the win.

The claims in §4 assume the shapes above; correct them against the decompiled source before writing code, and record what was verified in the ADR the way ADR-0007 records the routing traps.

## 4. Design

One Mongo collection, `workflow_queue`, bound to the shared `IMongoDatabase` singleton that `AddMongoPersistence` already registers. A `Shokunin.Queue.Mongo` engine assembly implements `WorkflowCore.Interface.IQueueProvider` directly — there is no third-party queue library to adapt (unlike the lock, which adapts Medallion), and no shared `Shokunin.Queue` port is needed because the only consumer is workflow-core itself; statecharts never enqueue.

### 4.1 Document shape and the dedup key

Each queue entry is one document whose `_id` is the deterministic composite `"{queueType}:{workItemId}"`. Making `_id` the natural key means duplicate enqueues collapse on `_id`'s own uniqueness with no separate unique index, and the same `workItemId` in two different `QueueType`s stays two distinct entries.

```
_id          : "Workflow:3f2a…"     // "{queueType}:{workItemId}" — dedup arbiter
queueType    : "Workflow"
workItemId   : "3f2a…"              // workflow-core's instance / event id
enqueuedAt   : ISODate              // claim-order tiebreak
claimedUntil : ISODate              // lease expiry; epoch/min value when unclaimed
claimedBy    : "pod-7" | null       // diagnostic only, never a correctness input
```

Do NOT give the document a member named `Id` and do NOT type any member as `MongoDB.Bson.ObjectId`. The driver's `IdMemberConvention` maps any `Id` member onto `_id` regardless of intent (the `EntityDocument` lesson, ADR-0032), and `SK0007` fails the build on an `ObjectId` member. `_id` is a domain-minted string, `ValueGeneratedNever` in spirit.

### 4.2 Enqueue and claim

`QueueWork(id, queue)` is an idempotent upsert on `_id`: insert `{ _id, queueType, workItemId, enqueuedAt = now, claimedUntil = min }` if absent, no-op if present. N pollers enqueuing the same runnable instance produce one document.

`DequeueWork(queue, ct)` is a single atomic `findOneAndUpdate`:

```
filter : { queueType: <queue>, claimedUntil: { $lt: now } }   // unclaimed or lease-expired
sort   : { enqueuedAt: 1 }                                    // oldest first
update : { $set: { claimedUntil: now + lease, claimedBy: podId } }
return : the document after update  (null when nothing matched)
```

The claim is a lease, not a delete. On successful *execution* the pod deletes the entry; if the pod dies mid-execution the lease expires and another pod re-claims. This is at-least-once delivery, which the platform already assumes everywhere — side-effect exactly-once is explicitly out of scope (platform doc §7.3, §11), state correctness rests on the sequence fence, and concurrent execution is stopped by the distributed lock. The queue weakens none of those; it is the efficiency layer, and the lock remains the correctness backstop exactly as today.

`IsDequeueBlocking` is `false` for v1: `DequeueWork` returns `null` when nothing is claimable and the host applies its own poll delay. A change-streams-backed blocking (push) variant that removes the dequeue poll is a later optimization (§10, decision D4), not v1 — it needs the replica set (already required, §10) and resume-token handling, and the pull model must be proven first.

`Start()` and `Stop()` are no-ops (or a connection warm-up). Indexes are NOT created here; they are the schema initializer's job (§5), which `HostComposition.InitializeSchema` runs before any hosted service — so the indexes exist before workflow-core calls `Start()`.

### 4.3 Correctness and liveness of dedup

Dedup on `_id` is safe for concurrent double-execution — one entry means one claim means one execution — but it has one honest gap: if an item is claimed (look in progress) and `QueueWork` fires again for it during that look, the re-enqueue no-ops against the still-present leased entry, and when the claimer deletes the entry on completion that second signal is gone.

This degrades to bounded latency, never to a stall or a double-execution. The runnable poller is the liveness backstop: `GetRunnableInstances` still returns the instance on the next cycle and re-enqueues it, so a dropped in-flight signal is recovered within one poll interval. Worst case is one-poll-interval latency between steps — the same latency `SingleNodeQueueProvider` already has for poller-driven progression, and consistent with the platform's "never silently stall" tenet (§2.2): the outcome is bounded delay with a guaranteed wake, not a lost instance.

This is precisely why v1 keeps the per-pod poller (§2): the poller is the liveness guarantee for the dedup gap. Any later move to coordinate or remove the poller (§10, decision D3) must first supply an alternative liveness guarantee for this gap.

```mermaid
sequenceDiagram
    participant P1 as Pod 1 poller
    participant P2 as Pod 2 poller
    participant Q as workflow_queue (Mongo)
    participant C as Some pod's consumer
    participant Lock as Distributed lock
    participant Exec as WorkflowExecutor

    P1->>Q: QueueWork(id)  upsert _id="Workflow:id"
    P2->>Q: QueueWork(id)  upsert _id="Workflow:id"
    Note over Q: second upsert no-ops — one entry, not N
    C->>Q: DequeueWork  findOneAndUpdate (claim lease)
    Q-->>C: id  (exactly one consumer wins)
    C->>Lock: AcquireLock(id)
    Lock-->>C: held
    C->>Exec: load + execute + persist
    Exec-->>C: done
    C->>Q: delete _id="Workflow:id"
    C->>Lock: release
    Note over P1,Q: if id is still runnable, next poll re-enqueues<br/>(liveness backstop for any dropped in-flight signal)
```

### 4.4 The claim-herd risk — the number to watch

Sorting the claim by `enqueuedAt` means every pod targets the oldest claimable document, so under contention pods race for the same document and the losers get WiredTiger `WriteConflict` retries. This is the exact way a queue fix can relocate the thundering herd from the lock to the claim rather than removing it.

It self-spreads under depth: a losing `findOneAndUpdate` re-evaluates its filter on retry and matches the *next* oldest document, so a deep queue naturally distributes claims across pods. The herd only bites when the queue is shallow — few claimable items, many pods — which is precisely when load is low and contention is cheap.

Do not tune this speculatively. Emit a `claimConflictRetries` counter (and queue depth, dequeue rate, lease-expiry reclaims) and read it under the same production-like five-pod load that surfaced the original lock contention. If claim retries stay bounded, the fix is clean; if they dominate at depth, add a bounded random claim skew (jitter the sort / sample among the oldest K) — but only then, and measured. This counter is the acceptance signal that the herd was removed, not merely moved.

## 5. Schema (ADR-0029)

A `MongoQueueSchemaInitializer : ISchemaInitializer`, registered `AddScoped<ISchemaInitializer>` by the adapter and picked up by `HostComposition.RunInitializers` alongside `MongoStatechartSchemaInitializer`. It ensures one index by explicit, greppable name:

- `ix_workflow_queue_claim` on `(queueType, claimedUntil, enqueuedAt)` — the claim predicate plus its sort. Built through the typed `IndexKeys` builder against the document type so element names come from `[BsonElement]` attributes, not hand-written strings (the `MongoStatechartSchemaInitializer` convention).

No separate unique index is needed: `_id`'s own uniqueness is the dedup arbiter (§4.1). `createIndexes` is idempotent and serialized server-side, so every pod runs the initializer at boot with no lease, exactly as the statechart initializer does (platform doc §7.2).

## 6. Wiring

Mirror `AddMongoLocking` exactly. Add one call to `HostComposition.AddPersistence`, Mongo branch, after `AddMongoLocking`:

```csharp
services.AddMongoWorkflowQueue(selection.ConnectionString, selection.DatabaseName);
```

`AddMongoWorkflowQueue`:

- Registers `WorkflowCore.Interface.IQueueProvider` as a singleton. Because `AddMongoPersistence` (which calls `AddWorkflow`, registering the default `SingleNodeQueueProvider`) runs earlier in the same branch, this later registration wins — the identical last-registration-wins override `AddMongoLocking` uses for `IDistributedLockProvider`.
- Binds the provider to the shared `IMongoDatabase` singleton `AddMongoPersistence` registered (resolve it from DI rather than opening a second `MongoClient`; the ordering in `AddPersistence` guarantees it is present). This differs from `AddMongoLocking`, which builds its own client for self-containment — the queue has no reason to, and reuse keeps one physical connection pool.
- Takes the same `Func<DateTimeOffset>` clock seam the statechart runtime registers, so lease expiry is testable with a fixed clock in one place.
- Registers `MongoQueueSchemaInitializer` as `AddScoped<ISchemaInitializer>`.

Nothing about workflow-core's host start/stop changes, and nothing in `WorkflowsInitializer` changes — the provider is resolved by workflow-core through DI when its host starts, after `InitializeSchema` has already ensured the index.

## 7. Placement and enforcement

- New engine assembly `engine/src/Shokunin.Queue.Mongo` — sibling to `Shokunin.Locking.Mongo` and `Shokunin.Persistence.Mongo`, same layer. It references the MongoDB driver, `WorkflowCore.Interface`, `Shokunin.Persistence.Abstractions` (for `ISchemaInitializer`), and the shared `IMongoDatabase`.
- **`ArchLayers.txt` must gain a line for the new assembly** before it will build (`SK0004`/`SK0005`/`SK0006`). This is a law change, reviewed as one (ADR-0028). The map is shared with `engine/src`, so place it beside the other engine adapters.
- `SK0007`: `_id` is a minted string, no `ObjectId` member, no store-assigned identity — clean by construction (§4.1). `SK0008` is a module-boundary rule and does not apply to engine assemblies.

## 8. Test plan — observable behavior, never counters

Per the platform's §2.2 discipline, assert persisted state and execution outcomes, not internal counts.

- **Dedup:** N concurrent `QueueWork(sameId)` then drain — exactly one `DequeueWork` returns the id, the rest return `null`, and exactly one execution occurs. Assert on the single execution, not on an enqueue counter.
- **Atomic claim:** M items, N concurrent consumers on real Mongo — every item is claimed by exactly one consumer, no id handed to two consumers concurrently.
- **Lease reclaim:** claim an item, do not complete it, advance the injected clock past the lease — the item becomes claimable again and is executed. This is the crash-recovery path.
- **Liveness backstop:** an in-flight re-signal dropped by dedup (§4.3) is recovered by the poller within one interval — integration-level, on a real host.
- **Multi-pod exactly-once:** N `WorkflowHost`s sharing one Mongo replica set, start K workflows, assert each completes exactly once with no double-execution. The replica set is already mandatory (platform doc §10), so this fixture is the same one the durable suite needs — build it once. This is also the load harness for the §4.4 `claimConflictRetries` measurement; assert it stays bounded, which is the "the herd was removed, not moved" acceptance gate.
- **Contract parity, for later:** shape the behavior suite so a future `Shokunin.Queue.Postgres` (SKIP LOCKED) runs the identical contract, mirroring the persistence/lock contract-suite discipline (platform doc §6.1). The contract is workflow-core's `IQueueProvider` semantics themselves; no Shokunin abstraction is introduced to host it.

This closes a real coverage gap noted in the platform doc §11: the durable and multi-pod proofs run on the relational backend today. The multi-pod queue proof above must run on a Mongo replica set, because the queue is the mechanism whose value the deployment actually depends on.

## 9. Rollout and kill-switch

The change is a composition-root selection, consistent with ADR-0021 — no runtime switch, no feature flag. The Mongo branch of `AddPersistence` gains the queue provider; Postgres is untouched (decision D2 decides whether it should be). Rollout is a deploy.

Kill-switch and pivot signal: this whole build is justified by one measured number. Before merging, re-run the five-pod production-like load and capture the lock-contention rate the queue is meant to remove; after, capture it again plus `claimConflictRetries`. If the lock contention does not drop materially, or if claim retries simply replace it at the same magnitude, the shared queue did not fix the problem — stop, and reconsider whether the dominant cost is actually the poller reads (decision D3) rather than the execution fan-out. Do not ship the queue on the belief it helped; ship it on the two numbers.

## 10. Scope and decisions to confirm before building

- **D1 — v1 is Mongo only.** The hurting deployment is Mongo; build `Shokunin.Queue.Mongo` first. Confirmed by the problem statement.
- **D2 — Postgres sibling: now or fast-follow?** Any multi-pod Postgres deployment has the identical `SingleNodeQueueProvider` fan-out. If a multi-pod Postgres deployment is live or near, `Shokunin.Queue.Postgres` (SKIP LOCKED — the first-class Postgres queue idiom) is a fast-follow behind the same contract suite. If Postgres is single-pod or contract-verification only, defer it. This must be a conscious choice, not a silent omission — Postgres left on `SingleNodeQueueProvider` is not a peer of a queued Mongo.
- **D3 — poller coordination is explicitly out of v1.** The residual N× `GetRunnableInstances` reads (§2) are not addressed. Attack them only if the post-queue load measurement shows them as a top offender, and only with a design that preserves the §4.3 liveness backstop the dedup gap depends on.
- **D4 — blocking/push dequeue via change streams is out of v1.** `IsDequeueBlocking = false` and poll-based for the first version; revisit once the pull model is proven and the dequeue poll itself is measured to matter.

## 11. Downstream doc updates

On acceptance:

- Write **ADR-0033** (next free number; 0000–0032 exist) distilling §§3–7 — the queue provider, the dedup-plus-poller-backstop correctness argument, and the `ArchLayers.txt` change.
- Amend `docs/orchestration-platform-design.md` **§7** to add the queue provider beside the lock substrate (today §7 covers only the lock and omits work distribution entirely), and **§11** to record the multi-pod queue proof as a task standing alongside "stand up the durable suite on a Mongo replica set."
