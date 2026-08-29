# 35. The entity is the only durable record of a transition; the workflow instance is ephemeral

Status: accepted

Supersedes the crash-recovery guarantee recorded in ADR-0022 (its "`persistSate: true` is why the crash-recovery guarantee survives this change unchanged" paragraph) and redefines what ADR-0014's split step is for.

## Context

A statechart transition currently has two durable records, and every concurrency hazard this repository has chased lives in the seam between them.

The first is the entity: `ApplyTransitionStep` commits a seq-fenced write and appends a `TransitionRecord`. That store is ours, and it is the truth the domain reads.

The second is workflow-core's own instance store. `StatechartDispatcher.Dispatch` runs the transition through `ISyncWorkflowRunner.RunWorkflowSync(..., persistSate: true)`, so the split-step instance is persisted per pointer. ADR-0022 chose that deliberately, to preserve a crash-recovery guarantee: a host that dies between `ApplyTransitionStep` and `EnterStateStep` leaves a resumable instance, and the background host finishes the transition on restart.

Reading workflow-core 3.14.0's source (`src/WorkflowCore/Services/SyncWorkflowRunner.cs`, tag `v3.14.0`, commit `a37e3e3`) rather than inferring from behavior showed that guarantee is narrower and more hazardous than recorded.

**It is partial.** The runner's loop is `await _executor.Execute(wf, token)` followed by `if (persistSate) await _persistenceStore.PersistWorkflow(wf, token)`. `ApplyTransitionStep`'s entity write commits inside `Execute`, against its own store; the pointer completion is not persisted until the next statement. A crash between those two lines leaves an entity already advanced to `seq = 1` and a persisted instance whose genesis pointer is still active. Recovery re-runs `ApplyTransitionStep`, its seq fence fails against the advanced entity, and the step terminates. The activity is never launched. `TransitionCrashRecoveryTests` does not cover this window: it crashes *inside* `EnterStateStep`, after `ApplyTransitionStep` completed as its own persisted pointer.

**It is unsafe where it does fire.** ADR-0022's carry-forward (a) is closed only for its state-safety half; the idempotency half remains open. Recovery re-runs the non-transactional `Launch` plus both `StartWorkflow` calls, double-launching the activity and duplicating the timer/bridge pair.

**It keeps a half-run transition alive past its lock.** `RunWorkflowSync` calls `QueueWork(id, QueueType.Index)` on its way out even when its deadline tripped, and the instance is persisted `Runnable`. So the background host can resume the remaining pointer after `Dispatch` has returned and its `await using` has released the per-entity lock — the shape issue #26 reports and issue #35 names. ADR-0022's premise that "the transition workflow does not park, so `RunWorkflowSync` genuinely runs to completion in a sub-second span" is true of the steps but not of the runner: `WorkflowExecutor.Execute` never checks the cancellation token itself, snapshotting the pointers active on entry and running them all, so the deadline is evaluated only *between* iterations — and ADR-0014's split step spans two.

So the second durable record buys a guarantee that misses one crash window, double-launches in another, and creates a live race in a third.

## Decision

### The workflow instance is ephemeral: `persistSate: false`

`StatechartDispatcher.Dispatch` runs the transition with `persistSate: false`. Nothing about a transition is written to workflow-core's instance store.

This is not a performance decision, though it is also that — it removes a `CreateNewWorkflow` and a `PersistWorkflow` per iteration from the hot path, and it stops `ActivitySweep` wading through `TransitionWorkflow` instances under its flat 1000-row cap while looking for activity outcomes.

It is a correctness decision. With no persisted instance there is no `QueueWork`, so a half-run transition cannot be resumed by anything, ever. Issue #35's residual stops being a race to be reasoned about and becomes structurally impossible. The transition runs inline, on the dispatcher's thread, inside the per-entity lock, and when that call returns the transition is over — successfully or not.

### A transition is atomic against the entity: it completes, or it is recorded as failed

The guarantee this system offers changes from *"crash recovery completes the transition"* to *"a transition either completes, or the entity records that it did not."*

That is a weaker promise about automatic progress and a stronger one about visibility, and visibility is what was actually missing. A transition that does not complete is not retried by the system; it is recorded against the entity and retried by an operator. An automatic retry that double-launches an activity is worse than a failure someone can see.

### The entity carries the incompleteness, because only the entity survives

`ApplyTransitionStep` marks the transition incomplete **inside its existing seq-fenced write**, and `EnterStateStep` clears that mark after the launch succeeds.

The mark is on the entity because the entity is the only thing that outlives the process. This is the specific reason the obvious alternative fails: a policy of "record the failure when it happens" cannot fire on a crash, because nothing is alive to write the record. A mark written *before* the risky half, in the same transaction as the state advance, is present precisely when nobody was there to report anything.

It also makes the failure queryable. An entity whose transition mark is uncleared is found by an ordinary entity query — no reconciler comparing two stores, no scan of workflow instances. That query is the operator surface the manual-retry policy needs, and without it the policy is an intention rather than a mechanism.

### `EnterStateStep` must be idempotent, and that is now a requirement rather than a carry-forward

Clearing the mark is a second write, so there is a window where the activity has launched and the mark is still set. An operator retry in that window relaunches. The design therefore depends on `EnterStateStep` being idempotent — ADR-0022 carry-forward (a)'s still-open idempotency half.

The dependency does not disappear under this decision; it moves, and moving it is most of the point. Today it is an unowned hole inside workflow-core's recovery path, reachable only by crashing a host. Here it is an explicit requirement on our own step, in our own code, provable by an ordinary test that runs the step twice.

### What ADR-0014's split step is for now

The split stops being a recovery mechanism. `EnterStateStep` remains a separate pointer purely as a side-effect boundary: the seq-fenced write is transactional and the launch is not, and keeping them apart is what lets the write be atomic at all. Nothing recovers a pointer any more, because no pointer is persisted.

## Consequences

**ADR-0022's crash-recovery paragraph no longer holds** and its `SyncTransitionRunTests` fact — which asserts the returned instance is retrievable from `IPersistenceProvider`, proving `persistSate: true` wrote real pointers — asserts a property this ADR deliberately removes. It must be rewritten to assert the opposite: that nothing was persisted.

**`TransitionCrashRecoveryTests` changes meaning.** It currently proves the host resumes a stalled instance. Under this decision the same crash must instead leave an entity with an uncleared transition mark, and the test should assert that, because the crash window it already lands deterministically is exactly the one worth pinning.

**A crash mid-transition no longer self-heals.** This is the accepted cost, stated plainly: an entity can sit with an incomplete transition until an operator acts. That is a deliberate trade of automatic progress for guaranteed visibility, made because the automatic progress on offer was partial and could double-launch.

**Issue #35 closes structurally** rather than by careful handling. Issue #26 is **not** claimed to be closed by this: its observed failure is a lock disappearing two seconds into a thirty-second deadline, which this decision does not explain. The at-park instrumentation added for it stays.

**Three implementation slices follow, in order:** `persistSate: false` with the dispatcher terminating any run that does not complete; the entity-side transition mark with the operator query that reads it; and `EnterStateStep` idempotency. The first is not safe to ship before the third, because it removes the recovery that currently papers over a re-launch — so the slices land together or the mark is not honored by a retry surface until idempotency exists.

## Alternatives considered

**Keep `persistSate: true` and terminate the instance on timeout.** The smaller change, and the one first recommended in discussion: on a timeout the process is still alive and can explicitly kill the instance, while a genuine crash never reaches that code and leaves recovery intact. Rejected because it preserves the two-store split and therefore keeps both the narrow crash window and the double-launch on recovery. It closes the race without addressing why the race was reachable.

**`persistSate: false` with a reconciler comparing entity state against running activity instances.** Rejected in favor of the entity-side mark, which needs no cross-store comparison. The mark is written in a transaction that already exists; a reconciler is a new moving part that must query two stores and decide what disagreement means.

**Making the state advance and the activity launch genuinely one transaction.** Not possible: the launch is a side effect against workflow-core's queue, outside our transaction boundary. This is the constraint ADR-0014's split exists to acknowledge, and it does not change here.
