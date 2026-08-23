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

- **Slice 0 — request pipeline chassis. Complete.** The transport substrate every later slice depends on: `ResultEndpoint<TRequest, TResponse>` mapping `Result`/`Error` to HTTP status, `FallbackExceptionHandler` plus one ProblemDetails contract for every failure class, `ICurrentUser` as the ambient-caller seam, versioned routes and the intra-module layer map enforced at compile time by six NotConfigurable analyzer rules (`SK0001`–`SK0006`, `docs/adr/0027-request-pipeline.md` and `docs/adr/0028-layer-dependency-analyzer.md`), OpenAPI plus Scalar, the OpenAPI-to-TypeScript codegen pipeline, and CI (build-test, codegen-drift, commit-lint). Merged as `e1be784` (#22). Its one shipped endpoint is `GET /v1/instances/{id}`, alongside test-support-only endpoints under `service/tests/Shokunin.Modules.TestSupport` that prove the chassis without reaching the deployed host.
- **Slice 1 — definition catalog.** List and read workflow/statechart definitions through HTTP, so a caller can discover what is deployable before asking to run it. Definitions are immutable and versioned; an entity pins the definition version it was created against and keeps running that pinned text for its whole life, never a later edit to the same definition id — settled already, and recorded here because Slice 2 depends on it.
- **Slice 2 — runtime hosting and point reads.** Register the statechart runtime in `Shokunin.Host` for the first time: `IStatechartDispatcher`, the activity launcher, the entity lock, and definition resolution. `EntityInstance` gains `DefinitionType` and `DefinitionVersion`, pinned at create, so an in-flight entity keeps running the definition text it started on regardless of a later edit to the same definition id. Endpoints: `POST /v1/entities`, `GET /v1/entities/{id}`, `GET /v1/entities/{id}/transitions`.
- **Slice 3 — command intake.** `POST /v1/entities/{id}/events` returns `202` with a `Location` of `/v1/commands/{id}`, backed by a durable `commands` table with a client-supplied command id for idempotency. Command status is ADR-0024's outcome vocabulary made client-visible: `pending`, `applied`, `dropped_unhandled`, `dropped_stale`, `error`. HTTP intake is the only caller that goes through the `commands` table; activity outcomes and escalation timers keep calling `Dispatch` directly, in-process, exactly as they do today.
- **Slice 4 — query surface.** A new `IEntityQuery` port with keyset paging and filters on type, state, status, and assignee, implemented on both the EF and Mongo adapters with a shared contract test, matching the ADR-0021 pattern every other cross-provider port already follows. `GET /v1/entities?...`.

### Carried into slices 1-4 from the chassis

Known traps and deferred work, recorded here because each one lands on a specific later slice rather than in the abstract.

- **A parameterless GET will not build until you exclude it from the document.** `FastEndpoints.Swagger` throws `NotSupportedException` on a request DTO with zero public properties. The fix is `Options(x => x.ExcludeFromDescription())` in `Configure()`, NOT `Description(b => b.ExcludeFromDescription())`, which is a minimal-API extension and the wrong surface. Slice 1's `GET /v1/definitions` is the first endpoint this hits. See issue #24.
- **A new bounded poll needs the timeout treatment.** `TestTimeouts.ToFinish(...)` and `SHOKUNIN_TEST_TIMEOUT_SCALE` currently cover `Shokunin.Statecharts.Durable.Tests` only. Any later slice adding integration tests with completion polls needs the same, and the classification rule in `CLAUDE.md` is what stops someone widening a window that asserts something did NOT happen.
- **Slice 2 inherits an unsolved not-found problem.** `GetInstanceStatusEndpoint` maps not-found by catching provider-specific exception types, because Mongo and EF/Postgres disagree on what an unknown id throws. `GET /v1/entities/{id}` will face the identical question. A `Guid.TryParse` guard was considered and rejected: it bakes a provider-specific id format into a provider-agnostic endpoint. The real fix is a provider-agnostic lookup seam on the persistence port, and Slice 2 is the natural place to build it rather than repeat the catch.
- **The generated client types free-form JSON as `void | null`.** A schema for `JsonElement?` carries no `type` keyword, so any later endpoint returning a JSON blob inherits a useless TypeScript type. The wire format is correct; only the generated type is not.
- **The cross-module analyzer rule is waiting on module number two.** `SK0004` covers the intra-module layer map. jig's cross-module rule, a module reaching another only through its `.Contracts` assembly, is deliberately unbuilt while there is one module and no `.Contracts` assembly for it to guard. `ModuleDiscovery` already excludes `*.Contracts` by name. See ADR-0028.

Working discipline for this arc, carried from the chassis slice: build the real service by hand before reaching for template parameterization, and treat the toy `kata-launch`/triage workflow as plumbing validation, not as one of the real workloads this arc must ultimately prove itself against.

## Honest caveats

- **Test-proven, not workload-proven.** The only consumers today are the test suite and the toy triage/kata workflow. The binding model — read-slice → typed step → write-slice → branch-on-enum — and the new HTTP surface are both assumptions the first real service consumer will stress. Expect to learn where they bend then.
- **Persistence is verified on Mongo, Postgres, and in-memory — not on every conceivable backend.** The `JObject` Bson serializer (ADR-0006) remains Mongo-specific and quarantined to the Mongo adapter; the EF/Postgres adapter needs no analogous hook, because EF stores that data as a JSON blob Json.NET round-trips natively. A fourth backend is a contained add behind the existing port shape, not a rewrite — see ADR-0021.
- **CI is proven, and it earned it.** All three jobs ran against PR #22 and went red four times before going green, each time for a genuine defect rather than a workflow mistake: a non-GUID instance id returning 500 instead of 404 on Postgres, workflow-core throwing on shutdown because its own DI registration stops the lifecycle publisher twice, a kata test fixture that only ever ran on Windows, and completion deadlines in `Shokunin.Statecharts.Durable.Tests` tuned for a workstation rather than a 2-core runner. Two of those were latent in `main` beforehand.
