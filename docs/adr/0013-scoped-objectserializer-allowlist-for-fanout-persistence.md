# 13. Widen the Mongo ObjectSerializer allow-list, scoped to workflow-core, for fan-out persistence

Status: accepted

## Context

ADR-0006 scoped a `JObject` serializer to `WorkflowInstance.Data`. This is a separate, independently latent Mongo concern that only a fan-out step on Mongo triggers.

MongoDB.Driver 2.19+ ships an `ObjectSerializer` with a restrictive type allow-list — a deserialization-gadget guard. A BSON field typed as `object` only round-trips types the allow-list admits, and the driver default admits none of `WorkflowCore.*`. workflow-core persists each execution pointer's control state as `WorkflowCore.Models.ControlPersistenceData` behind such an `object` field, written by **every `WorkflowStep` with more than one `Child`** — the `Sequence` fan-out mechanism ADR-0011 uses for `parallel` and ADR-0012 uses for `schedule`. So a fan-out instance persists on the first tick but fails to *deserialize* on resume: it sticks `Runnable` and never completes.

This was invisible for the entire ADR-0011 arc because every container test runs on an **in-memory** host, which never exercises `ControlPersistenceData`'s BSON round-trip. The ADR-0012 `schedule` durability proof was the first fan-out on Mongo and hit the wall immediately — which means the already-merged `parallel` port was persistence-broken on Mongo, and untested.

## Decision

In `ScopedWorkflowDataSerialization.EnsureRegistered()` — the Mongo-only registration seam of ADR-0006 — also register a process-wide `ObjectSerializer` whose allow predicate is:

```csharp
new ObjectSerializer(type =>
    ObjectSerializer.DefaultAllowedTypes(type)
    || (type.FullName?.StartsWith("WorkflowCore.") ?? false))
```

The driver's own default guard, widened by *exactly* the `WorkflowCore` namespace and nothing more. **Never `ObjectSerializer.AllAllowedTypes`, never an unconditional-true predicate** — that disables the deserialization-gadget guard the `ObjectSerializer` exists to provide, and is the one change a future editor must not make (the code says so inline). Registered idempotently behind the same one-time latch as ADR-0006's member serializer: two hosts in one process — the restart-durability tests — must not double-register.

Corollary discipline: **any new container that fans out (>1 `Child`) needs a Mongo persistence test**, not just in-memory. In-memory coverage is blind to this entire failure mode.

## Consequences

`parallel` and `schedule` — and any future fan-out — persist and resume on Mongo. Because the allow-list is namespace-narrow, the guard still rejects arbitrary application types, so the blast radius is one namespace, consistent with ADR-0006's refusal to swap anything globally. The cost is that this *is* a process-wide serializer registration (unlike ADR-0006's per-member scope): the `object`-typed payload is workflow-core's own, reached inside the driver's control-state (de)serialization, so a `BsonClassMap` member map cannot target it and a scoped predicate on the global `ObjectSerializer` is the only public seam. That predicate is the narrowest form that works.

## Enforced by

A `parallel`-on-Mongo regression test: a two-branch `parallel` loaded through `Load(json)`, run on a Mongo host, must reach `Complete` with both branches' side effects in a *fresh* persistence read of `Data` — exercising the BSON write/read path the `ObjectSerializer` guards, not just process memory. It **fails** (instance stuck `Runnable`, never `Complete`) with the allow-list predicate reverted, confirming it exercises the fix rather than passing vacuously. The single-`Child` `delay`/`recur` Mongo durability tests (ADR-0012) stay green, confirming the widened predicate does not regress non-fan-out persistence.

## 2026-08-20 note (persistence-provider rework, ADR-0021)

This ADR is a Mongo-adapter fact, not an engine fact. The widened `ObjectSerializer` allow-list registration lives in `ScopedWorkflowDataSerialization.EnsureRegistered()` in `Shokunin.Persistence.Mongo`, not in the engine library. The EF/Postgres adapter needs no equivalent: `Shokunin.Persistence.Postgres.Tests/FanOutOnPostgresTests.cs` proves the same multi-`Children` `ControlPersistenceData` fan-out round-trip Task 6 closed against a real Postgres container, because EF's base provider stores `ControlPersistenceData` as a JSON string blob with no `ObjectSerializer`-style type allow-list in the path at all. See ADR-0021 for the full provider-adapter decision.
