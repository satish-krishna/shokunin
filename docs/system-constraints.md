# System constraints and design truths

**What this document is.** The facts a design must satisfy, separated from the decisions we made in response to them. Constraints hold whether or not our decisions were right. Decisions live in `docs/adr/` and are fallible — several recorded there were built on premises this document now contradicts.

**How to use it.** Read this before re-opening an architectural question, and treat it as the ground floor. If a decision in an ADR conflicts with a **Verified** fact here, the fact wins and the decision needs rewriting. If it conflicts with an **Assumed** entry, the entry is the thing to go and check.

**Evidence grades.** Every entry is marked:

- **Verified — source.** Read in workflow-core's own source (`v3.14.0`, re-verified at `v3.22.0`). Clone it: `git clone --depth 1 --branch v3.22.0 https://github.com/danielgerlag/workflow-core` outside this repository. Do not decompile and do not infer from behavior.
- **Verified — experiment.** Reproduced by running something, with the observation recorded.
- **Assumed.** Believed, load-bearing, and *not* independently checked. These are the entries most likely to be wrong.

A claim that is neither verified nor marked assumed does not belong in this document.

---

## 1. workflow-core 3.22.0

The one hard rule that shapes everything below: **never fork it.** Every constraint here is therefore a wall to design around, not a bug to patch.

### 1.1 `RunWorkflowSync` executes inline, on the calling thread

**Verified — source** (`src/WorkflowCore/Services/SyncWorkflowRunner.cs`).

```csharp
while ((wf.Status == WorkflowStatus.Runnable) && !token.IsCancellationRequested)
{
    await _executor.Execute(wf, token);
    if (persistSate) await _persistenceStore.PersistWorkflow(wf, token);
}
```

There is no background queue involved in the execution. The caller's thread *is* the executor. Anything a step does that blocks — an HTTP call, a slow store read — blocks the caller directly.

**Verified — experiment:** a parked step's stack trace contains the caller's own frames, up to and including the test method.

### 1.2 A sync-run timeout does not throw; it returns a still-`Runnable` instance

**Verified — source.** The `timeOut` overload is nothing but `new CancellationTokenSource(timeOut).Token`. When the deadline passes, the loop condition goes false and the method **returns** the instance, unthrown, with `Status == Runnable`.

Anything that treats a sync-run timeout as an exception is wrong. This codebase did, in a comment, for months.

### 1.3 The timeout is evaluated *between* executor iterations, never inside one

**Verified — source** (`src/WorkflowCore/Services/WorkflowExecutor.cs`). `Execute` snapshots the pointers active on entry and runs them all. It never checks the cancellation token itself; the token is only passed down to `ExecuteStep`, and the surrounding `catch (Exception ex)` swallows an `OperationCanceledException` into the *step-error* path.

Consequence: a single long step runs to completion regardless of the deadline, and a workflow split across two pointers evaluates the deadline in the gap between them.

### 1.4 `RunWorkflowSync` queues the instance even when its deadline tripped

**Verified — source.** `QueueWork(id, QueueType.Index)` is called on the way out unconditionally when `persistSate` is true, and the instance is persisted `Runnable`. A half-run workflow is therefore resumable by the background host after the synchronous call has returned — and after any lock the caller held around it has been released.

### 1.5 `RunWorkflowSync` holds a workflow-core host lock for the entire run

**Verified — source.**

```csharp
if (!await _lockService.AcquireLock(id, CancellationToken.None)) throw new InvalidOperationException();
try { /* the whole execution loop */ } finally { await _lockService.ReleaseLock(id); }
```

Two details worth knowing: the acquisition uses `CancellationToken.None`, so it can block indefinitely regardless of the `timeOut` given; and on failure it throws a bare `InvalidOperationException()` with no message.

**This contradicts any claim that the host-lock provider only ever sees short, poll-rate traffic.** It also sees a lock held for as long as a transition takes.

### 1.6 There is no reference-indexed or entity-indexed instance query

**Verified — source** (`src/WorkflowCore/Interface/Persistence/IWorkflowRepository.cs`). The complete read surface is: by id, by a set of ids, all runnable instances as-at a time, and an `[Obsolete]` `GetWorkflowInstances(status, type, createdFrom, createdTo, skip, take)`.

Asking "does an instance with reference X exist?" therefore costs a scan with client-side filtering. It cannot be on a hot path.

### 1.7 The instance id cannot be chosen by the caller

**Verified — source** (`src/providers/WorkflowCore.Persistence.EntityFramework/Services/EntityFrameworkPersistenceProvider.cs`):

```csharp
workflow.Id = Guid.NewGuid().ToString();   // line 45 — overwrites whatever was set
```

`StartWorkflow` exposes no instance-id parameter either; its `workflowId` argument is the *definition* id.

**Consequence, and it is a hard one:** deterministic instance ids are impossible, so the cheap O(1) existence check (`GetWorkflowInstance(deterministicId)`) is unavailable. Combined with 1.6, **exactly-once *starting* of a workflow is not achievable through the public API.** Any exactly-once guarantee must be enforced in a store we own.

### 1.8 `LifeCycleEventPublisher` is registered twice and its `Stop()` is not idempotent

**Verified — decompilation** (predates the source clone; re-verify against source when next touched). One instance is registered under two contracts — as `ILifeCycleEventPublisher` and, via a factory, as an `IBackgroundTask` — and `WorkflowHost.StopAsync` stops it on both paths. The second `Stop()` throws `NullReferenceException` or `ObjectDisposedException` depending on shutdown ordering, each wrapped in an `AggregateException` because `Stop()` is a sync wrapper over `StopAsync().Wait()`.

A no-op publisher is not a workaround: the activity spine subscribes to the same hub.

### 1.9 Branching and retry traps

**Assumed** (recorded from earlier decompilation work, not re-verified against the clone): a string `NextStep` is ignored at runtime; `Id == 0` is the genesis pointer; outcomes match on null; native retry is uncapped.

These are exactly the sort of claim that should be re-checked against the clone before anything depends on them again.

### 1.10 `QueueConsumer.Execute` invokes `ExecuteItem` directly on its single dequeue-loop thread until the first async yield

**Verified — source** (`src/WorkflowCore/Services/BackgroundTasks/QueueConsumer.cs:53,125`, `WorkflowConsumer.cs:49-68`). `QueueConsumer.Start` launches `Execute()` on one `TaskCreationOptions.LongRunning` thread and calls `var task = ExecuteItem(item, waitHandle, activity)` directly without `Task.Run`. When `SingleNodeLockProvider.AcquireLock` (`Task.FromResult(true)`) and `GetWorkflowInstance` both complete synchronously — which happens intermittently on loopback Postgres/Mongo reads — `WorkflowConsumer.ProcessItem` enters `WorkflowExecutor.Execute` and the step's `RunAsync` still on `QueueConsumer.Execute`'s single dequeue-loop thread. Any synchronous blocking work before a step's first real `await` therefore stalls all subsequent workflow dequeues until that step yields.

**Verified — experiment (issue #50):** stack capture inside `RacingGate.MaybeBlock` caught `WorkflowCore.Services.BackgroundTasks.QueueConsumer.Execute()` directly beneath `ApplyTransitionStep.RunAsync` on the failing runs (~1 in 10 on a 2-core machine), deadlocking the two-party barrier until `BarrierBudget` elapsed. Yielding at step entry (`await Task.Yield();`) in `ApplyTransitionStep` and `EnterStateStep` eliminates the deadlock (30/30 consecutive passes on 2 cores).

---

## 2. Postgres, locking, and providers

### 2.1 A Postgres advisory lock is session-scoped

**Verified — experiment.** It dies with the connection that took it and nothing in Postgres expires it. An idle-connection reaper that closes the session releases the lock silently, while the holder's handle is still undisposed.

### 2.2 DistributedLock disables keepalive by default and multiplexes by default

**Verified — experiment.** `KeepaliveCadence` defaults to `Timeout.InfiniteTimeSpan`, so a connection holding a lock and doing nothing else issues no traffic at all. `UseMultiplexing` defaults on for a connection-string provider.

**Verified — experiment:** with a keepalive configured, the holding backend's `pg_stat_activity.state_change` advances; without it, it is frozen.

### 2.3 Postgres and Mongo disagree on string ordering unless the column is pinned

**Verified — experiment.** Postgres sorts by locale-aware collation by default; Mongo sorts by binary byte order. A keyset walk whose tiebreak is a string id silently skips or repeats rows on whichever provider disagrees.

`COLLATE "C"` must be on the **column**, not the `ORDER BY` — collating only in the sort produces an index the sort cannot use, reintroducing a sort node while masking the divergence.

**A case-based fixture (`"a"`, `"B"`, `"b"`) is required to detect this.** A punctuation-based fixture sorts identically under both collations on at least one Postgres build and passes even with the collation removed.

### 2.4 Every entity write path advances `seq`

**Verified — source (ours).** `Save` and `SaveWithLog` both issue `Seq = entity.Seq + 1` on every provider. Any operation that must modify an entity *without* advancing `seq` needs its own port method; there is no way to opt out of the advance on the existing ones.

This matters because `seq` is the epoch: an escalation timer armed at `seq = N` is gated out as stale the moment `seq` moves past N.

### 2.5 The Mongo driver maps any member named `Id` onto `_id`

**Verified — experiment.** `IdMemberConvention` does this regardless of `[BsonId]`. A document type that wants its own `Id` semantics must not have a member called `Id`, and any uniqueness it needs must come from an explicit index rather than `_id`'s implicit one.

### 2.6 EF column drift is loud; index and constraint drift is silent

**Verified — experiment.** EF emits SQL naming every mapped column, so a model column with no migration fails on the first query. It emits no SQL naming an index, unique constraint, check constraint, default value, or max length — so drift in those is completely invisible, and a green suite will happily ship a constraint that does not exist.

`dotnet ef migrations has-pending-model-changes` arrived in EF Core 9; following the `WorkflowCore 3.22.0` / EF Core `9.0.22` upgrade (ADR-0035), that check is now available alongside `EfModelDriftGate`.

---

## 3. Environment and test-harness constraints

### 3.1 `-maxcpucount:1` is required, not tidiness

**Verified — experiment.** Without it, a solution-level `dotnet test` launches one vstest invocation per project via MSBuild's parallelism, and the Mongo-backed and Testcontainers-backed suites contend. Reproduced as **1 failure in 18 solution-wide runs**; the same project alone, or the solution with the flag, was reliably green over many runs.

`RunConfiguration.MaxCpuCount` in `test.runsettings` does **not** fix this: it serializes sources within one vstest invocation, which is not what a solution-level run does.

### 3.2 CI is a two-core runner and materially slower than a workstation

**Verified — experiment.** Deadlines tuned locally time out there with nothing actually wrong. `SHOKUNIN_TEST_TIMEOUT_SCALE` (default `1.0`, `3` on CI) scales completion waits.

**A negative assertion must never be scaled.** Widening a window that asserts something did *not* happen changes what the test proves rather than making it more reliable. Same for a domain timing the scenario itself measures.

### 3.3 This workstation does not reproduce the CI concurrency failures

**Verified — experiment.** Nine attempts at issue #26's race locally — six of the single test, three of the whole project, all under `SHOKUNIN_TEST_TIMEOUT_SCALE=3` — produced zero reproductions against roughly one-in-four on CI.

The scale variable widens deadlines; it cannot manufacture scheduling pressure. **A green local run is not evidence about a CI concurrency defect.**

### 3.4 Keycloak facts established by running it

**Verified — experiment.** `KC_FEATURES` is `organization`, **singular** — the plural exits code 2. Keycloak 26 renamed the bootstrap admin variables to `KC_BOOTSTRAP_ADMIN_USERNAME`/`_PASSWORD`. `kc.sh export` cannot run via `docker exec` against a live dev-mode server, because the embedded H2 database file-locks against the running JVM.

`account` appears in the `aud` of essentially every token any Keycloak client on any realm mints, so validating against it validates nothing.

---

## 4. The flaky inventory, read as defects

Historically, ten quarantined test cases across five open issues had removed three of this engine's four load-bearing correctness proofs from the blocking suite. Those issues have since been diagnosed and resolved one by one:

| Property | Issue | Resolution |
|---|---|---|
| Entering a deadline state arms its escalation bridge | #45 (closed) | Fixed in PR #59: wait for the dispatch entering `deploy` before checking arming. |
| The seq fence prevents a lost update under two concurrent valid events | #50 (closed) | Fixed in PR #62: yield at entry of `ApplyTransitionStep` / `EnterStateStep` so synchronous `IEntityStore` I/O never stalls `QueueConsumer.Execute` (see 1.10). |
| A definition cursor advances correctly past an absent row | #44 | Fixed: advance past the 1ms BSON `DateTime` boundary between publishes in `DefinitionStoreContractTests` and removed the `Stability=Flaky` trait. |
| Crash recovery neither double-applies nor drops an activity | #52, #60 | Fixed: silence the abandoned `host1`'s `RunnablePoller` / `EventConsumer` / `IndexConsumer` at the crash point so the "crashed" host cannot keep polling the shared database and stealing `ScheduledCommand`s or `activity.launched` events from `host2`. |
| The per-entity lock serializes two dispatches | #26 (closed) | Issue closed, though `StaleEnterStateReadTests` still carries `[Trait("Stability", "Flaky")]` pending sustained green runs in `flaky-quarantine`. |

**A trap worth keeping in mind.** The obvious fix for a timing-shaped failure is to widen the wait. Every single issue above turned out to be a concrete scheduling or test-isolation defect (synchronous dequeue-loop blocking, 1ms BSON timestamp collision, or an un-silenced "crashed" host competing on the shared database), never a timeout that needed blind widening. Measure and capture a trace before touching any deadline.

---

## 5. Premises we got wrong

Recorded so a fresh reading knows where this codebase's confidence has been misplaced before. Each of these was written down as fact, acted on, and was false.

- **"A sync-run timeout throws."** It does not (1.2). A comment asserted this and the dispatcher's error handling was built on it, so a half-finished transition was reported to callers as fully handled.
- **"The host-lock provider serves poll-rate traffic only."** It also holds a lock for an entire transition (1.5). This premise is what justified leaving connection multiplexing enabled on it.
- **"Crash recovery completes the transition."** It misses the window between the entity write committing and `PersistWorkflow` running, and where it does fire it can double-launch, because the idempotency half of that guarantee was never closed.
- **"Removing instance persistence is unsafe until step idempotency lands."** Backwards. Persistence is what *enables* the re-run that can double-launch; removing it reduces the exposure.
- **"Quarantining the per-entity-lock regression test is like the others."** It is not: that test is not unreliable, it is a correct test reporting a real race. Quarantining it stops the build going red on a defect that is still present.
- **"Two green quarantine runs are evidence the lock fix worked."** They were runs of the *control* test, which asserts the defect reproduces without a lock. They said nothing about the fix.

---

## 6. Questions a fresh reading should ask

Deliberately phrased as questions, with the constraints that bear on them, and with no answer supplied.

1. Given 1.7 and 1.6, where should an exactly-once guarantee for a side effect live — and what is the smallest thing that can enforce it in a store we own?
2. Given 1.4 and 1.5, is running a transition synchronously under a lock the right shape at all, or is it an accommodation to an API that does not support what we want?
3. Given 1.1, is executing steps on the caller's thread acceptable for a request-facing path, or does it need a boundary?
4. Given section 4, what would have to be true before the concurrency guarantees are considered proven again — and is any current decision resting on a guarantee that is only quarantined rather than held?
5. Given 2.4, is `seq` doing too many jobs at once — write fence, epoch for staleness, and ordering tiebreak?
