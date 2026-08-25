# Slice 3 — command intake

- Date: 2026-08-25
- Status: approved, not yet implemented
- Depends on ADR-0015 (durable dispatch), ADR-0021 (per-provider adapters), ADR-0022 (epoch gate and crash recovery), ADR-0024 (outcome vocabulary), ADR-0027 (request pipeline), ADR-0029 (provider-owned schema), ADR-0030 (domain-minted identity), ADR-0031 (definition catalog), ADR-0032 (runtime hosting).

## The problem

An entity created through `POST /v1/entities` can only be advanced in-process, by a caller holding `IStatechartDispatcher` directly. There is no HTTP door. Slice 2 named this as Slice 3's whole subject.

Opening that door is not simply another endpoint, because of two facts the roadmap's one-paragraph description did not say out loud.

**`IStatechartDispatcher.Dispatch` returns `Task`. Void.** ADR-0024's outcome vocabulary — `transitioned`, `dropped_stale`, `dropped_unhandled`, `error` — exists today only as an `Activity` span tag and an `ILogger` record. Nothing returns it. `dropped_unhandled` is not even decided in the dispatcher; it is stamped deeper, inside `ApplyTransitionStep`, onto the ambient span. So "command status is ADR-0024's outcome vocabulary made client-visible" requires plumbing a verdict out of a durable workflow run that currently only whispers it into a trace backend. That is an engine change, and it is the load-bearing risk in this slice — not the table.

**`ResultEndpoint`'s creating overload hardcodes `201`.** This slice needs `202`. That is a change to the one class SK0001 exists to funnel every endpoint through, so it must be a deliberate widening rather than an endpoint quietly calling `Send.ResponseAsync` for itself.

## What is being built

`POST /v1/entities/{id}/commands` accepts one event for one entity, records it durably against a client-supplied command id, dispatches it, and answers `202 Accepted` with a `Location` of `/v1/commands/{commandId}`. `GET /v1/commands/{id}` reads that record back.

### One noun for the resource

The route is `commands`, not `events`, and this deviates deliberately from ROADMAP.md's original `POST /v1/entities/{id}/events` — that sentence named the route after `events` and the readback after `commands`, which is two nouns for one interaction and was an inconsistency rather than a distinction.

There are genuinely two things here, and only one of them is a resource. The EVENT is `prd.approved`: the engine's word, used everywhere as `StateEvent`, `eventType`, `TransitionRecord.Event`, and ADR-0024's `event_type` tag. It is a value inside a request, not something addressable. The COMMAND is the attempt to apply that event, carrying a client-supplied id, a fingerprint, and an outcome. That is what is durable and what has a URL.

So a caller creates a command on an entity, the command names an event, and the command is addressable — while the engine's `event` vocabulary survives untouched where it belongs, in the request body and the transition log.

Rejected: naming the readback resource `events` instead, to match the original route. The status vocabulary is what rules it out — it would produce an EVENT whose status is `dropped_unhandled`. An event that was dropped was never an event; it was a request that got refused. Naming the receipt after the thing it may have failed to deliver is exactly the conflation this section exists to remove.

### The wire contract

The command id travels in the BODY as `commandId`, not as an `Idempotency-Key` header. It is a durable, addressable resource with its own route in this design rather than a transport-level retry hint, and a body field keeps it in the same place the OpenAPI document and the generated TypeScript client already describe every other field. Requiring it is deliberate: a server-minted fallback would make the idempotency optional in practice, which defeats it.

The request is `{ commandId, event, payload? }`. The entity id comes from the route. The actor comes from `ICurrentUser`, never from the body, and is what populates `StateEvent.By` and therefore the `TransitionRecord`'s `By` — letting a caller name themselves in the payload would put a forgeable value into the audit log.

`GET /v1/commands/{id}` returns the command resource, or `404` for an unknown id. The response carries `commandId`, `entityId`, `event`, `status`, `detail`, `createdAt`, and `resolvedAt`. It does NOT carry the fingerprint or `preDispatchSeq`: both are internal arbitration state, and exposing the fingerprint would invite clients to compute it themselves and depend on its algorithm.

HTTP intake is the ONLY caller that goes through the commands table. Activity outcomes (`ActivityOutcomeDispatcher`) and escalation timers (`EscalationDispatchStep`) keep calling `Dispatch` directly, in-process, exactly as they do today. They are not commands; they are the machine talking to itself.

## Decisions

### Processing model: inline dispatch, the row as a receipt

The endpoint writes the `pending` row, dispatches synchronously within the request, resolves the row to its terminal status, and returns `202`. There is no background worker and no queue drain.

This is not a compromise made for simplicity — it matches what the runtime already does. `StatechartDispatcher.Dispatch` runs the transition through `ISyncWorkflowRunner.RunWorkflowSync` under the per-entity lock, start to finish, with `persistSate: true`. It does not park. `EnterStateStep` calls `StartWorkflow` for any activity and for the escalation pair and returns immediately; those children go on workflow-core's background queue and run off this stack. So the split is already exactly where an HTTP intake would want it:

- Synchronous, inside `Dispatch`: load, lock, epoch gate, guard resolution, the one seq-fenced write plus its log append, and the LAUNCH of any activity or timer.
- Asynchronous, after `Dispatch` returns: the activity actually running, the deadline actually counting down, and whatever event those route back later.

`202` is therefore honest rather than decorative. `applied` means "this event moved the entity", never "the downstream work finished" — the work the entity is now waiting on is genuinely still in flight.

### The outcome channel: `Dispatch` returns a verdict

`StateEventInput` gains an `Outcome` member, riding the same instance-`JObject` channel `PostWriteSeq` already rides. `ApplyTransitionStep` writes it at each of its three exits: the committed transition, the unhandled drop, and the activity-failed mark. `IStatechartDispatcher.Dispatch` becomes `Task<DispatchOutcome>` and composes the final verdict from what it already has in hand:

| Decided where | Value |
|---|---|
| The epoch gate, before any workflow run | `DroppedStale` |
| `RunWorkflowSync` returns a `Terminated` instance | `Error` |
| Otherwise, read back off `instance.Data` | `Transitioned`, `DroppedUnhandled`, or `Failed` |

`DispatchOutcome` is a new enum in `Shokunin.Statecharts.Durable`. Its members are named against `StatechartDiagnostics.Outcomes`' frozen strings, and the mapping between them lives in one place, so the span tag and the return value cannot drift apart by copy-paste — the same argument ADR-0024 makes for freezing the tag keys.

The unknown-entity path keeps throwing. That is not an outcome; it is a bad request, and the service catches it into `Error.NotFound`.

Rejected: a second `DispatchWithOutcome` method alongside a still-void `Dispatch`. Nothing would have recompiled, and the next person would have had to know which of two doors on one seam tells the truth. That is the shape that let the Mongo `DataType` defect live undetected for the life of the durable engine.

Rejected: inferring the outcome in the service by comparing entity `seq` before and after. It cannot distinguish unhandled from stale from error, which is the entire vocabulary this slice promises, and it re-derives an answer the runtime already knew.

Call sites cost nothing. `ActivityOutcomeDispatcher` and `EscalationDispatchStep` discard the value; several already fire `Dispatch` through a non-awaited `Task.Run`.

### The chassis: an explicit success status

`SendResultAsync`'s creating overload takes an explicit success status instead of a hardcoded `201`. Existing three-argument call sites keep `201` by default; the events endpoint passes `202`. Status mapping stays in one class, which is the entire reason `ResultEndpoint` exists.

Rejected: a separate `AcceptedEndpoint` base type. It would give SK0001's single-status-mapping story two homes, which is worse than widening the one home by a parameter.

### Idempotency: fingerprint, and 409 on mismatch

The row stores a fingerprint of the request. A replay whose fingerprint matches returns the stored row and its status without dispatching again. A replay whose fingerprint DIFFERS is a `409`: the caller reused an idempotency key for different work, and answering `applied` for a body that was never applied is a silent lie of exactly the kind this repo has shipped before.

The fingerprint is a SHA-256 over canonical JSON — recursively key-sorted, whitespace-free — of `(entityId, eventType, payload)`. It is deliberately NOT a hash of the raw request bytes: a proxy or a differently-configured serializer that reorders keys or reflows whitespace would then `409` a semantically identical retry, and an idempotency mechanism that fails on the exact retry it exists to serve is worse than no mechanism at all.

### Pending rows: re-dispatch only if the entity has not moved

A row can be left `pending` — a crash mid-request, a cancelled connection, or, far more commonly, an exception out of `Dispatch` itself. The row records the entity's `seq` as read immediately before dispatch. On a replay of a `pending` row with a matching fingerprint:

- **`seq` unchanged** — nothing committed, so nothing can be double-applied. Re-dispatch and resolve the row.
- **`seq` advanced** — the outcome is genuinely unknowable. Resolve the row as `error` with an explicit indeterminate message rather than re-applying an event that may already have committed.

The second arm can under-report: a concurrent unrelated event advances `seq` while ours never ran, and the client is told `error` for a command that simply did not happen. That is the deliberate trade. Under-reporting an outcome is recoverable by the client; double-firing a state event is not.

Rejected: returning `pending` and never re-dispatching. A crashed row would be permanently pending, the client would poll a status that can never change, and the only fix would be the sweeper this slice deliberately does not build.

Rejected: always re-dispatching a pending row. That is at-least-once delivery. A crash between the fenced write and the row update makes the retry re-apply the event — usually `dropped_unhandled` against the new state, but a self-loop or a state that accepts the same event double-fires.

### Failure out of `Dispatch` leaves the row pending and still returns 202

`Dispatch` blocks up to 30 seconds on the entity lock and up to 30 seconds on the sync run, both hardcoded in the engine today. Under contention, an HTTP request can therefore block for that long, and a lock timeout throws.

That failure lands on the pending path: the row stays `pending`, the endpoint returns `202` with its `Location`, the client retries with the same command id, the seq guard finds the entity unmoved, and the retry re-dispatches. The recovery path above is therefore load-bearing traffic rather than rare crash cleanup — which is a considerably better reason to have built it.

No timeout knob is added to the engine in this slice. Threading a configurable lock wait through `StatechartDispatcher` without deciding what value is right for an HTTP caller would ship a knob nobody knows how to set. Recorded as an open edge.

### Unknown entity is a 404 and writes nothing

`Dispatch` throws `InvalidOperationException` for an unknown entity id today. The endpoint catches it into `Error.NotFound` before any row is written. A command against a nonexistent entity is a bad request, not a durable fact worth a receipt.

### Reserved event types are rejected at intake

HTTP intake rejects event types in the `ActivityConventions` reserved namespace with a `400`. A client able to POST `activity.succeeded` could complete an activity that never ran; one able to POST `activity.failed` could forge the terminal failure mark that `ApplyTransitionStep` writes without a matching transition. HTTP intake accepts domain events only. The activity spine keeps its in-process door, which is the only caller that has any business using those types.

This is the one rule in this slice that the roadmap did not ask for. It is included because the alternative is an authorization hole opened by omission on the day the door opens.

## Module and persistence

`Shokunin.Modules.Entities` owns the table and both endpoints. A command is meaningless without its entity, shares data with nothing else, and needs nothing from another module — entity existence comes from the engine's `IEntityStore`, not from a sibling module's contracts, so SK0008 is satisfied without ceremony. A third module would buy a boundary nobody crosses.

The module gains its first persistence assemblies, mirroring `Shokunin.Modules.Definitions.Persistence.*` exactly:

- `Shokunin.Modules.Entities.Persistence.Postgres` — `CommandsDbContext`, its design-time factory, its own migration under its own `MigrationsAssembly`/`MigrationsHistoryTable` constants, `PgCommandStore`, and a registration extension taking a connection string (ADR-0029: schema is owned by the assembly that owns the data).
- `Shokunin.Modules.Entities.Persistence.Mongo` — `CommandDocument` with EXPLICIT translation from `CommandRecord` (never driver-mapped directly: the half-done retrofit on `EntityInstance` and `TransitionRecord` recorded in ROADMAP.md is a warning, not a precedent to extend), `MongoCommandsSchemaInitializer` creating a unique index on `commandId`, `MongoCommandStore`, and a registration extension.

Both are composed from `HostComposition.AddPersistence`'s existing reviewed branch, alongside `AddDefinitions*Persistence`.

### The port

```csharp
public sealed record CommandRecord(
    string CommandId,
    string EntityId,
    string EventType,
    string Fingerprint,
    long PreDispatchSeq,
    CommandStatus Status,
    string? Detail,
    DateTime CreatedUtc,
    DateTime? ResolvedUtc);

public enum CommandStatus { Pending, Applied, DroppedUnhandled, DroppedStale, Error }

public interface ICommandStore
{
    Task<CommandRecord?> Read(string commandId, CancellationToken ct);
    Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct);
    Task<Result<Unit>> Resolve(string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct);
}
```

**Correction, 2026-08-25 (Task 11):** this sketch originally named `DateTimeOffset CreatedAt`/`DateTimeOffset? ResolvedAt` and a `DateTimeOffset resolvedAt` parameter on `Resolve`. The implementation uses `DateTime` (UTC) throughout instead, matching the codebase's established UTC-`DateTime` convention elsewhere; the sketch above has been updated to match the code rather than left disagreeing with it. See ROADMAP.md's Slice 3 completion entry and ADR-0033.

`Create` returns `Error.Conflict` for a duplicate command id, on both providers. It does NOT throw. This follows the module-port convention `IDefinitionStore` established — every expected failure is a modeled `Result`, and only the ENGINE port `IEntityStore` throws `ConcurrencyException`, because it predates that convention and serves a different layer. A module port that throws would force every caller into a try/catch the surrounding code does not use.

`CommandId` is the primary key and is GLOBALLY scoped, not scoped per entity, because `/v1/commands/{id}` is a top-level route and must address exactly one thing. No `PseudoKey` is minted: the client supplies the identity, which satisfies ADR-0030's actual requirement — identity is never assigned by the store.

`Create` racing itself is possible (two concurrent first-uses of one command id). The unique key on both providers arbitrates it, and the loser retries the read path, landing on the replay branch.

### Command ids need the guard entity ids got

A command id is a route segment and a Postgres column, so it inherits both hazards `EntityId` already guards: the 200-character Postgres cap versus Mongo's index-key limit, and a `/` breaking the route. Rather than copy `EntityId` into a `CommandId` twin — precisely the copy-paste drift this repo keeps paying for — extract `ResourceId.Validate(value, label)` into `Shokunin.SharedKernel` and have `EntityId` delegate to it unchanged. Behavior is identical and `EntityId`'s existing tests stay green as written, which is the point: this is a refactor with a second caller, not a behavior change.

## Request flow

```mermaid
sequenceDiagram
    participant C as Client
    participant E as POST /v1/entities/{id}/commands
    participant S as ICommandStore
    participant D as IStatechartDispatcher
    C->>E: commandId, event type, payload
    E->>E: validate ids, reject reserved event types
    E->>S: Read(commandId)
    alt existing, fingerprint differs
        E-->>C: 409
    else existing, terminal status
        E-->>C: 202 + Location (pure replay, no dispatch)
    else existing, pending, entity seq advanced
        E->>S: Resolve(error, indeterminate)
        E-->>C: 202 + Location
    else existing, pending, entity seq unchanged
        E->>D: Dispatch
        E->>S: Resolve(mapped status)
        E-->>C: 202 + Location
    else new
        E->>S: Create(pending, preDispatchSeq)
        E->>D: Dispatch
        E->>S: Resolve(mapped status)
        E-->>C: 202 + Location
    end
```

Every success arm answers `202` with the same `Location`. A client cannot tell a first submission from a replay by status code, and should not need to — the command resource carries the truth.

### Status mapping

| `DispatchOutcome` | `CommandStatus` | Wire |
|---|---|---|
| `Transitioned` | `Applied` | `applied` |
| `Failed` (activity-failed mark) | `Applied` | `applied` |
| `DroppedUnhandled` | `DroppedUnhandled` | `dropped_unhandled` |
| `DroppedStale` | `DroppedStale` | `dropped_stale` |
| `Error` | `Error` | `error` |
| not yet dispatched, or dispatch threw | `Pending` | `pending` |

The activity-failed mark maps to `applied` because it DID write a seq-fenced entity change and a transition record. It is not a separate client-facing status, and adding one would expand a vocabulary the roadmap froze. In practice a client cannot reach it anyway, since intake rejects the reserved event types that produce it.

## Testing

`CommandStoreContractTests` with a Postgres subclass and a Mongo subclass, matching the ADR-0021 pattern every other cross-provider port follows. Duplicate `Create` must surface as `ConcurrencyException` on both.

`EntitiesModelDriftTests` calling `EfModelDriftGate` against `CommandsDbContext` — the fourth context this repo owns, and the fourth such fact. Index, unique-constraint, and max-length drift is otherwise completely silent.

Integration tests against BOTH providers. Slice 2's finding was that Postgres-only coverage hid a total Mongo failure for the entire life of a subsystem; a Postgres-only suite here would be the same mistake with the same excuse.

Slice 2's other lesson governs the assertions: a walk that cannot fail when a piece of wiring is removed is not proof of that wiring. Concretely:

- The idempotency fact asserts that EXACTLY ONE `TransitionRecord` exists after two identical POSTs. Deleting the replay short-circuit turns it red. Asserting only that both responses were `202` would not.
- The pending-recovery fact drives a real re-dispatch against a real pending row, not a mocked store.
- The seq-guard fact advances the entity between the first and second POST and asserts the row resolves to `error` and that NO new transition record was written.
- The reserved-event-type fact asserts the entity is untouched, not merely that the response was `400`.
- The outcome-plumbing facts extend `DispatchTelemetryTests`, which already drives all four paths; each gains a paired assertion on the RETURNED value, so the span tag and the return value are proven to agree rather than assumed to.

Any new completion poll uses `TestTimeouts.ToFinish(...)` from `engine/tests/Shokunin.TestSupport`, never a second mechanism, and the classification rule in CLAUDE.md governs which waits scale.

The TypeScript client is regenerated and committed, or CI's `codegen-drift` job fails the pull request.

## Out of scope

- **A background sweeper.** Recovery is client-driven by design. A sweeper would need a claim/lease protocol and another lifecycle component, and this slice deliberately adds no lifecycle component at all.
- **Listing or cancelling commands.** Point reads only. Listing belongs with `IEntityQuery`'s paging idiom in Slice 4 rather than inventing a second one here.
- **`GET /v1/entities?...`** — Slice 4.
- **The statechart lifecycle-in-the-wrong-module wrinkle** recorded in ADR-0032's open edges. This slice adds no lifecycle component, so it neither fixes nor worsens it.
- **A configurable dispatch timeout.** See the open edges below.

## Open edges

- An HTTP request can block up to 30 seconds on the entity lock plus up to 30 seconds on the sync run, both hardcoded in the engine. The pending-and-retry path makes this recoverable rather than fatal, but it is not tuned, and a real deployment will want it to be.
- The `seq`-advanced arm of pending recovery can report `error` for a command that never ran, when an unrelated concurrent event moved the entity. Deliberate: under-reporting is recoverable, double-firing is not.
- Command rows are never pruned. The table grows with traffic, unbounded, exactly as the definitions table does. Retention is a decision neither slice has made.
