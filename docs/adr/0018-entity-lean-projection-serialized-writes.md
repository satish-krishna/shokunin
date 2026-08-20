# 18. Entity state is a lean durable projection; the store is the source of truth; every write is serialized and fenced

Status: proposed

## Context

The statechart entity (ADR-0015) lives for months and absorbs hundreds of events. Two failure modes have to be designed out from the start, because both are cheap to prevent now and expensive to unwind later. The first is bloat: a record that accumulates every activity's full output — the build log, the test report, the diff — grows into a slow, multi-kilobyte-or-worse row that is reloaded on every single event. The second is corruption: two events for the same entity applied concurrently produce a lost update or a torn read, and an event-driven state machine with a lost transition is quietly, permanently wrong.

## Decision

**The entity row is a lean projection — identity, current state, a status projection, and domain data that holds facts and references, never activity blobs.** The build artifact, the test run, the diff live in the activity workflow and are pointed to from the entity by a reference, not copied into it. The status enum — `in-progress`, `waiting-on-human`, `failed`, `timed-out`, `completed` — is a *projection*, updated by the events an activity emits: the activity owns its own lifecycle, and the field is a materialized read-model for querying ("every feature waiting on a human"), never a second source of truth that can drift from the activity's real state. History is a *separate append-only transition log* — from-state, event, the guard that fired, to-state, actor, timestamp — which is the audit trail business processes demand and is free to grow unbounded, because a log is cheap to archive whereas a live entity is not.

**Every write to the entity row goes through one sequenced, fenced path.** A monotonic sequence (an optimistic-concurrency token, backed by the per-entity lock) guards each mutation, and no out-of-band patch is allowed to bypass it — not even a change to a single trivial property such as an assignee. That same path validates `data` against the definition's authored `dataSchema` (ADR-0020) on write, open — declared fields type-checked, undeclared fields allowed through — so a malformed write is rejected before it persists rather than silently corrupting a record that lives for months. Assignee and its kind are ordinary entries in the lean data, mutated by ordinary events through the serialized path; there is no task-management subsystem, and reassignment changes *who* without changing *state*, which is exactly why it is data and not a transition (ADR-0019).

## Consequences

The record stays cheap to load on every event even after a long life, and bulk and history live where they belong — in activity instances and in the append-only log. The single-writer invariant is what makes the status projection trustworthy and the transition log a faithful order; drop it and both rot. This puts the per-entity lock on the critical path: it is the fenced, renewing cluster lock already designed for the service (a spike and a written plan in the planning repo), now a requirement rather than a someday — fencing for state safety, renewal for throughput, and neither, on its own, buys side-effect exactly-once for the activities a transition launches, which remains the activity's own idempotency concern. A future need for a task offered to a group, where one of several candidates claims it, is genuinely more than a scalar property — a claim protocol with contention — and would reuse this same lock; it is not built speculatively (ADR-0019).

## Enforcement (planned)

Two events racing for one entity apply in a serialized order with no lost update and no torn read. The status field always reflects the last activity event, never a stale value. The record's serialized size stays bounded across a long, many-event lifecycle — references, not blobs — while the transition log alone reconstructs the full history and audit trail.
