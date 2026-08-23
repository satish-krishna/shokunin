# Shokunin Roadmap

The forward view — what is built, what is committed to follow, and where the current arc stands. The load-bearing *decisions* live in `docs/adr/`; this file is the *sequence* and the intent behind it.

## Where v1 stands

`Shokunin.Workflows` v1 is shipped: a schema-driven orchestration engine on unmodified workflow-core 3.14.0 (no fork), under `engine/src/Shokunin.Workflows`. A custom JSON-to-`WorkflowDefinition` loader replaces `WorkflowCore.DSL`; workflow data is a Newtonsoft `JObject`; steps bind typed DTOs over it via JSONPath/JMESPath; branching, error handling with engine-enforced `maxRetries`, load-time validation, and a runtime unmatched-outcome fail-fast are all in. See `NOTES.md` for what it does and how a host wires it.

On top of that, the statechart runtime has landed as a second, sibling engine library — `engine/src/Shokunin.Statecharts` — with its own arc of accepted ADRs (0015–0026): SCXML/XState-derived semantics, JMESPath-first-match guards, a lean-projection entity store with serialized writes, the parked-event escalation timer for human-in-the-loop steps, a per-entity distributed lock (now unified with workflow-core's own host-level lock under madelson/DistributedLock, ADR-0025, with Redis removed from the architecture entirely), BCL `Activity`-and-`ILogger` observability with one trace per dispatch, and DI-primary step construction with a load-time fail-fast (ADR-0026).

Persistence is no longer Mongo-and-in-memory only. Per-provider adapter libraries (ADR-0021) put Mongo, Postgres (EF), and in-memory behind the same engine-level ports, and all three are verified backends: a shared contract test (`EntityStoreContractTests`) runs against each real implementation, not just one.

## The library / service split (ADR-0001)

The engine libraries under `engine/src/` remain the reusable orchestration core, provider-agnostic and framework-agnostic. The deployable **`Shokunin` service now exists**, under `service/`: `service/src/Shokunin.Host` is the composition root, `service/src/Shokunin.Modules.Workflows` is its first module, `service/src/Shokunin.Web` and `service/src/Shokunin.SharedKernel` are its shared transport and cross-module contracts, and `service/tests/Shokunin.IntegrationTests` proves it end to end through `SkeletonAppFactory`. Anything hosting-, UI-, or cluster-shaped belongs here, not in `engine/`.

The **distributed lock no longer belongs to the service alone.** ADR-0023 and ADR-0025 landed it in the engine, under `engine/src/Shokunin.Locking` plus its per-provider adapters `Shokunin.Locking.Postgres` and `Shokunin.Locking.Mongo` — the statechart runtime needed per-entity locking to be correct on its own terms, well before any HTTP surface existed to ask for one. The service consumes it the same way it consumes any other engine port; it does not own it.

## Committed follow-ons (engine, not yet built)

Roughly in priority order:

1. **Multi-step saga / compensation blocks.** v1 supports a single `compensateWith` step only.
2. **Full path-vs-schema compatibility validation.** v1 checks `outputPath` syntax only; `inputPath` is unchecked (no tractable path-into-schema API found yet).
3. **Numeric-enum routing.** v1 requires string-serialized routing enums (`StringEnumConverter`) and rejects numeric ones at load.

## The service phase: the API surface arc

The service is being built as a five-slice arc, each slice a real, shippable increment rather than scaffolding for the next one.

- **Slice 0 — request pipeline chassis. Complete.** The transport substrate every later slice depends on: `ResultEndpoint<TRequest, TResponse>` mapping `Result`/`Error` to HTTP status, `FallbackExceptionHandler` plus one ProblemDetails contract for every failure class, `ICurrentUser` as the ambient-caller seam, versioned routes enforced at compile time (`SK0001`–`SK0003`, `docs/adr/0027-request-pipeline.md`), OpenAPI plus Scalar, the OpenAPI-to-TypeScript codegen pipeline, and CI (build-test, codegen-drift, commit-lint). Its one shipped endpoint is `GET /v1/instances/{id}`, alongside test-support-only endpoints under `service/tests/Shokunin.Modules.TestSupport` that prove the chassis without reaching the deployed host.
- **Slice 1 — definition catalog.** List and read workflow/statechart definitions through HTTP, so a caller can discover what is deployable before asking to run it. Definitions are immutable and versioned; an entity pins the definition version it was created against and keeps running that pinned text for its whole life, never a later edit to the same definition id — settled already, and recorded here because Slice 2 depends on it.
- **Slice 2 — runtime hosting and point reads.** Register the statechart runtime in `Shokunin.Host` for the first time: `IStatechartDispatcher`, the activity launcher, the entity lock, and definition resolution. `EntityInstance` gains `DefinitionType` and `DefinitionVersion`, pinned at create, so an in-flight entity keeps running the definition text it started on regardless of a later edit to the same definition id. Endpoints: `POST /v1/entities`, `GET /v1/entities/{id}`, `GET /v1/entities/{id}/transitions`.
- **Slice 3 — command intake.** `POST /v1/entities/{id}/events` returns `202` with a `Location` of `/v1/commands/{id}`, backed by a durable `commands` table with a client-supplied command id for idempotency. Command status is ADR-0024's outcome vocabulary made client-visible: `pending`, `applied`, `dropped_unhandled`, `dropped_stale`, `error`. HTTP intake is the only caller that goes through the `commands` table; activity outcomes and escalation timers keep calling `Dispatch` directly, in-process, exactly as they do today.
- **Slice 4 — query surface.** A new `IEntityQuery` port with keyset paging and filters on type, state, status, and assignee, implemented on both the EF and Mongo adapters with a shared contract test, matching the ADR-0021 pattern every other cross-provider port already follows. `GET /v1/entities?...`.

Working discipline for this arc, carried from the chassis slice: build the real service by hand before reaching for template parameterization, and treat the toy `kata-launch`/triage workflow as plumbing validation, not as one of the real workloads this arc must ultimately prove itself against.

## Honest caveats

- **Test-proven, not workload-proven.** The only consumers today are the test suite and the toy triage/kata workflow. The binding model — read-slice → typed step → write-slice → branch-on-enum — and the new HTTP surface are both assumptions the first real service consumer will stress. Expect to learn where they bend then.
- **Persistence is verified on Mongo, Postgres, and in-memory — not on every conceivable backend.** The `JObject` Bson serializer (ADR-0006) remains Mongo-specific and quarantined to the Mongo adapter; the EF/Postgres adapter needs no analogous hook, because EF stores that data as a JSON blob Json.NET round-trips natively. A fourth backend is a contained add behind the existing port shape, not a rewrite — see ADR-0021.
- **CI is unverified until the first pull request goes through it.** `.github/workflows/ci.yml`'s three jobs (build-test, codegen-drift, commit-lint) have been written and reasoned through, but none has yet run against a real GitHub Actions pull request event. Treat it as unproven until it has.
