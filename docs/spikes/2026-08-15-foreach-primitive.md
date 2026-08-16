# Spike: does the stock `Foreach` primitive survive a JMESPath-over-`JObject` collection source?

Date: 2026-08-15

## Verdict: GREEN — no wall

The stock `WorkflowCore.Primitives.Foreach` primitive iterates a JMESPath-selected `JObject` array through the public programmatic-definition API, with no DLINQ and no fork.
The two genuine unknowns both resolved YES on the first attempt:

- `MemberMapParameter` accepted the multi-node source lambda `(object data) => (IEnumerable)binder.Select((JObject)data, "items")` — no special API accommodation needed.
- `context.Item` correctly carried the per-item `JToken` into the child body.

Because the answer is GREEN, ADR-0002's no-fork rule is not tested by this spike — there is no rejecting call or exception to surface. The loader port reuses the primitive as-is.

## The collection-source mechanism

The collection is wired as a `MemberMapParameter` whose source lambda calls `IPathBinder.Select(JObject, string)` — the same binder mechanism `SchemaStep.OutcomeFrom` already uses at runtime.
This confirms ADR-0005's "no-LINQ, `JObject`-plus-path" bet extends cleanly from step I/O binding to control-flow inputs: the primitive's `Collection` parameter does not care whether the source lambda closes over a JSONPath/JMESPath binder or a plain in-memory collection, as long as it returns an `IEnumerable`.

```mermaid
flowchart LR
    A[WorkflowInstance.Data: JObject] --> B["IPathBinder.Select(data, 'items')"]
    B --> C[MemberMapParameter source lambda]
    C --> D[Foreach.Collection]
    D --> E[context.Item per iteration]
    E --> F[Child step body]
```

## Sequential run (Task 1)

`RunParallel:false` against the primitive's `true` default gives this test real teeth (strict ordering): the body ran once per item, with the correct per-item value observed in order (a, b, c), and the workflow reached `Complete` and continued to the after-step.

## Parallel run and the shared-`JObject` risk (Task 2)

With `RunParallel:true`, the external thread-safe sink recorded every item exactly once on every run — the stock primitive drops no items under parallel fan-out. Fan-out correctness of item execution is the primitive's job, and it held.

Safe concurrent mutation of a shared `JObject` is a separate question, and it is NOT guaranteed. The shared-`JObject` `seen` `JArray` survivor count was 5/5 across 6 local runs at n=5 items, so no data loss was observed — but the race is real by construction (unsynchronized `JArray.Add` from concurrent children). State plainly: **"not observed" is not "safe."** A real workflow that writes per-item results into the shared `JObject` under `RunParallel` needs per-item output isolation or a downstream merge — this is the fan-out/join-into-`JObject` risk noted in the design memory.

Two caveats on the parallel evidence, carried over honestly from review:

1. `RunParallel:true` equals the primitive's default (`true`), so the parallel test does not prove the `RunParallel` input binding "took effect" — unlike the sequential test's false-vs-true contrast.
2. The sink-count assertion passes whether the branches truly overlapped OR workflow-core serialized them internally — so the parallel test proves "fan-out-tolerant completion + every item counted," not "genuinely concurrent execution."

## Boundary behavior (Task 3)

An empty collection produced 0 item runs; a single-element collection produced 1 run. Both reached `Complete` and ran the after-step with no stall. The hand-built container's post-loop `Next()` routes through a null-matching `ValueOutcome`, and that routing works even for the empty-collection path.

## Scope boundary

This spike does not cover the `Schedule`/`Recur` durable-timer path. That is the second proof obligation, must be proven on Mongo (in-memory timers differ from Mongo-persisted ones across a process restart), and is tracked separately.

## Implication for the port

GREEN means the loader port reuses the `Foreach` primitive with a JMESPath-delegate collection. Next steps, in order:

1. `foreach` loader port (JSON `foreach` → this hand-built shape).
2. `If`/`While`/`Parallel` reuse the same substrate.
3. `Delay`/`Schedule`/`Recur`.
4. Delete `WorkflowCore.DSL`.
