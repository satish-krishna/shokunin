# Shokunin Roadmap

The forward view — what has shipped through **`v0.6.0`**, what is planned next, and the known technical debt / open edges still carried in the codebase. Load-bearing architectural *decisions* live in [`docs/adr/`](docs/adr/0000-record-architecture-decisions.md) (ADR-0001 through ADR-0036); system invariants live in [`docs/system-constraints.md`](docs/system-constraints.md); this file is the *sequence* and current state.

---

## Where Shokunin Stands (`v0.6.0`)

Shokunin is now a complete, **bare-bones, domain-agnostic** orchestration platform — spanning the core .NET engines, modular hosting and persistence packages, a typed TypeScript HTTP client, and an embeddable Angular 22 Studio UI — published in lockstep under the MIT license to GitHub Packages.

### 1. Engine Core (`engine/src/`)

- **Workflow engine (`Shokunin.Workflows`, `Shokunin.Workflows.Http`)**: Schema-driven JSON workflow orchestration on unmodified `WorkflowCore 3.22.0` (no fork, ADR-0002) targeting `.NET 10`. Standardized on **`System.Text.Json`** (`JsonObject` workflow data, global `camelCase` naming, strict string-only routing enums, `Corvus.Text.Json.*` for RFC 9535 JSONPath, JMESPath, and Draft 2020-12 JSON Schema validation, and BCL `JsonSchemaExporter`; ADR-0035). Supports typed `SchemaStep<TInput, TOutput>` contracts with mandatory `IStepMetadata`, nested control-flow containers (`foreach`, `if`, `while`, `parallel`, `recur`, `schedule`), `onError` with engine-enforced `maxRetries` and single-step `compensateWith`, load-time validation (`C1–C13`), and runtime unmatched-outcome fail-fast.
- **Statechart engine (`Shokunin.Statecharts`)**: Durable SCXML/XState-style statechart entities with JMESPath-first-match guards, lean-projection entity storage with serialized writes, parked-event SLA escalation timers for human-in-the-loop states, per-entity distributed locking (`Shokunin.Locking.{Postgres,Mongo}` via `madelson/DistributedLock`, ADR-0025), **parent/child entity hierarchies** (`parentId`, `children.*` JMESPath rollups, bottom-up `child.changed` propagation, crash reconciliation; #77), lifted runtime limits (#73), and BCL `Activity`/`ILogger` observability.
- **Pluggable persistence (4 durable backends + in-memory, ADR-0021)**:
  - **PostgreSQL** (`Shokunin.Persistence.Postgres`, EF Core `9.0.22`)
  - **SQLite** (`Shokunin.Persistence.Sqlite`, EF Core `9.0.22`; #81)
  - **MongoDB** (`Shokunin.Persistence.Mongo`, scoped `JsonObjectBsonSerializer`)
  - **FileSystem** (`Shokunin.Persistence.FileSystem`, zero-container folder-backed store with zero-scan in-memory parent index; #65, #67, #80)
  - **In-memory** test doubles (`InMemoryEntityStore`)
  - Both the persistence contract suite (`EntityStoreContractTests`, `EntityQueryContractTests`) and the durable statechart runtime suite (`Shokunin.Statecharts.Durable.Tests`) run against real Postgres and Mongo backends (#38, #62, #63).

### 2. Service API, Modular Hosting & Packages (`service/src/`, `clients/typescript/`)

The initial API surface arc (Slices 0 through 5A) and modular hosting refactor are complete:

- **Slice 0 — Request pipeline chassis. Complete (#22, #61).** `ResultEndpoint<TRequest, TResponse>`, unified `ProblemDetails`, `ICurrentUser`, OpenAPI (`/openapi/v1.json`) + Scalar via `FastEndpoints.OpenApi 9.0.0`, OpenAPI-to-TypeScript codegen + `codegen-drift` CI gate, and compile-time Roslyn architecture rules `SK0001`–`SK0006` (ADR-0027, ADR-0028).
- **Slice 0.5 — Provider-owned schema & identity. Complete (#27).** Assembly-owned `ISchemaInitializer` migrations (EF migrations + Postgres advisory-locked bootstrap via `ISchemaBootstrapCoordinator`, Mongo index creation), domain-minted `PseudoKey`, and `SK0007` forbidding store-assigned identity (ADR-0029, ADR-0030).
- **Slice 1 — Definition catalog. Complete (#28).** Immutable, versioned workflow and statechart catalog (`Shokunin.Modules.Definitions`, `SK0008`, ADR-0031), soft deprecation, entity version pinning, and automatic catalog-driven workflow registration on publish and startup (`CatalogWorkflowRegistrar`, ADR-0036).
- **Slice 2 — Runtime hosting & point reads. Complete (#29).** `POST /v1/entities`, `GET /v1/entities/{id}`, `GET /v1/entities/{id}/transitions`, `StatechartCatalog` over `IDefinitionTextResolver`, and activity outcome route-back (ADR-0032).
- **Slice 3 — Command intake. Complete (#31).** `POST /v1/entities/{id}/commands` (`202` + `Location`) and `GET /v1/commands/{id}` with SHA-256 canonical payload fingerprinting, atomic `ICommandStore.TryClaim` concurrency fence, frozen snake_case wire vocabulary (`pending`, `applied`, `dropped_unhandled`, `dropped_stale`, `error`), and `OpenApiDocumentTests` verifying declared vs. actual response status codes (ADR-0033).
- **Slice 4 — Query surface & hierarchy reads. Complete (#32, #77).** `IEntityQuery` with keyset paging, `COLLATE "C"` byte-order parity across providers, exact-match filters (`type`, `state`, `status`, `parentId`, `rootOnly`), `GET /v1/entities/{id}/children/summary`, and database-pushed group-max paging/filtering on `GET /v1/definitions` (ADR-0034).
- **Slice 5A — Pluggable authentication & authorization. Complete (#42, #70, #71).** Default-deny endpoint enforcement (`SK0009` + build-time validation via `ValidatingShokuninServiceProviderFactory`), `Shokunin.Auth.Jwt` (Keycloak defaults + custom OIDC issuer hooks), `Shokunin.Auth.LocalToken` (zero-JwtBearer loopback desktop sidecar auth), and `UseCustomAuth<TCurrentUser>()` for embedded ASP.NET Core hosts.
- **Discovery module. Complete (#74).** `Shokunin.Modules.Discovery` + `Shokunin.Modules.Discovery.Http` exposing `/v1/discovery/capabilities`, `/v1/discovery/steps`, and `/v1/discovery/workflows` from registered `IStepMetadata` and catalog definitions.
- **Modular hosting & lockstep public publishing. Complete (#68, #71, #78; ADR-0036).** Toy Kata/Triage domain steps removed from the service (#68; turnkey example moved to [`examples/hierarchy/`](examples/hierarchy/README.md)). Modules split into domain + `*.Http` assemblies enabling:
  - Headless in-process hosting (`Shokunin.Hosting`) with unified `ShokuninRuntimeHostedService`
  - Dedicated or embedded ASP.NET Core hosting (`Shokunin.Hosting.AspNetCore`)
  - Single-provider persistence bundles (`Shokunin.Hosting.Persistence.{Postgres,Mongo,Sqlite,FileSystem}`)
  - Typed TypeScript client (`@satish-krishna/shokunin-client`) with `createShokuninClient({ baseUrl, getAccessToken })` supporting bearer auth and all discovery/hierarchy/entity/command APIs.

### 3. Shokunin Studio UI (`ui/`, `service/src/Shokunin.Studio.AspNetCore`)

- **Three deployment modes (#75, #76)**: Standalone Interactive Demo (`ui/`), bare-bones embeddable Angular 22 library (`@satish-krishna/shokunin-studio` via `provideShokuninStudio`), and turnkey self-hosted ASP.NET Core wrapper (`Shokunin.Studio.AspNetCore`).
- **Visual & Guided Authoring (#82, #83)**:
  - **Guided Mode (default)** for business users: 5-step Statechart Lifecycle wizard (with live schema-driven **Dry-Run** simulator), 4-step Workflow wizard (Discovery step picker, plain-English retry/failure policies, real-time validation), `localStorage` unpublished **Local Drafts** with explicit **Approve & Publish**, and schema-driven Entity creation & action dispatch forms.
  - **Advanced Modes**: Bidirectional lossless switching between Guided, Visual Canvas, Split, Raw Monaco JSON, and Diff views.
  - **Host branding & extensibility**: Bare-bones library ships strictly with *"Start Blank"*; host apps inject domain starter blueprints (`templates`), custom navigation grouping, CSS design tokens, and reactive light/dark synchronization (`isDark` / `.dark`).
- **Consumer docs & walkthrough (#83, #85)**: End-to-end host + Studio integration handbook ([`docs/consuming-shokunin.md`](docs/consuming-shokunin.md)) and narrated 2-minute walkthrough ([`docs/media/shokunin.mp4`](docs/media/shokunin.mp4)).

---

## What's Next (Planned Arc)

Roughly in priority order:

### 1. First Production Host Integration (Dojo)
Embed Shokunin (`Shokunin.Hosting.AspNetCore` + `@satish-krishna/shokunin-studio` + domain `SchemaStep`s + custom branding/templates) into **Dojo** as the first real production consumer. Everything built to date is test-proven rather than workload-proven; Dojo will stress-test the binding model, guided authoring UX, host theming, and live runtime ergonomics under real domain workflows.

### 2. Slice 5B — Multi-Tenancy *(required before multi-org exposure)*
Slice 5A delivered authentication and scope authorization, **not** tenant isolation. Today every authenticated caller sees every tenant's data, and `GET /v1/commands/{id}` remains globally scoped (allowing guessed command IDs to read another caller's receipt or squat on an ID).
- Settled design in [`docs/superpowers/specs/2026-08-27-auth-slice-5-design.md`](docs/superpowers/specs/2026-08-27-auth-slice-5-design.md): map tenant from the OIDC `organization` claim, add `TenantId` to entity, command, transition-record, and definition rows across all persistence providers, enforce filtering inside the persistence adapters rather than at call sites, resolve tenant from the work item on background paths, and scope command IDs to `(tenantId, commandId)`.

### 3. Multi-Pod Shared Workflow Queue Provider
In multi-pod deployments, `WorkflowCore`'s default `SingleNodeQueueProvider` fans every runnable instance out to all N pods, causing N−1 wasted distributed lock acquisitions per cycle.
- Design drafted in [`docs/workflow-queue-provider-design.md`](docs/workflow-queue-provider-design.md) (`Shokunin.Queue.Mongo` implementing `IQueueProvider` with deterministic `"{queueType}:{workItemId}"` deduplication and atomic lease claiming, extensible to Postgres).

### 4. Engine & Runtime Hardening
1. **Sync-run timeout lock safety ([#35](https://github.com/satish-krishna/shokunin/issues/35))**: `StatechartDispatcher.Dispatch` currently holds the per-entity lock across `RunWorkflowSync(timeOut: 30s)`; if the sync wait times out, the lock is disposed while the background transition workflow can continue executing. Needs fencing/cancellation or transition-atomicity hardening designed against the current multi-provider store architecture.
2. **Multi-step saga / compensation blocks**: `Shokunin.Workflows` currently supports a single `onError.compensateWith` step rather than a multi-step compensation sequence.
3. **Static `inputPath`-vs-schema compatibility validation**: Load-time validation checks `outputPath` syntax and step DTO schemas, but `inputPath` static path-into-schema checking remains unbuilt.
4. **EF Core 10 alignment**: Upgrade `Shokunin.Persistence.{EntityFramework,Postgres,Sqlite}` from EF Core `9.0.22` to EF Core 10 once upstream `WorkflowCore.Persistence.{PostgreSQL,Sqlite,EntityFramework}` drop their EF Core 9 pin (ADR-0002, ADR-0036).
5. **Optional `assignee` / work-queue filtering**: If human-in-the-loop consumers need assigned work queues, add one nullable `Assignee` column and filter clause on top of the Slice 4 `IEntityQuery` / `ListEntitiesEndpoint` shape.

---

## Known Technical Debt & Open Edges

Items verified as still open in `main`:

- **No tenancy yet (Slice 5B)**: No row carries `TenantId` and command IDs are globally scoped (`GET /v1/commands/{id}` cross-caller leak). Safe today only for single-tenant deployments or deployments where all authenticated callers belong to the same trust boundary.
- **Sync-run timeout releases the per-entity lock ([#35](https://github.com/satish-krishna/shokunin/issues/35))**: See *Engine & Runtime Hardening* above.
- **WorkflowCore Postgres host-lock multiplexing ([#48](https://github.com/satish-krishna/shokunin/issues/48))**: Re-examine leaving connection multiplexing enabled on `WorkflowCore`'s Postgres host-lock provider in `PostgresLockingRegistration.cs`.
- **EF Core 9 pin for in-process `.NET 10` hosts (ADR-0036)**: `Shokunin.Hosting.Persistence.Postgres` and `.Sqlite` pin EF Core `9.0.22` to match `WorkflowCore 3.22.0`. An in-process `.NET 10` host using EF Core 10 for its own `DbContext` will hit a package version conflict until WorkflowCore upgrades; MongoDB and FileSystem bundles carry no EF Core dependency.
- **`EntityStatus` ordinal storage**: `EntityRow.Status` (EF integer) and `EntityDocument.Status` (BSON int32) still persist `EntityStatus` by ordinal rather than by string name. Appending new enum members at the end is safe; reordering or inserting in the middle would silently reinterpret existing rows and break `GET /v1/entities?status=`.
- **Timestamp precision & type inconsistencies**: Mongo BSON truncates `CreatedUtc` to millisecond precision while Postgres `timestamptz` preserves microseconds (provider ordering parity holds for equal *stored* values). `EntityInstance.ClosedAt` remains `DateTimeOffset?` against the UTC `DateTime` convention used on `CreatedUtc`, `CommandRecord`, and `DefinitionRecord`.
- **Deferred query indexes & two-host migration race test**: Filter-specific composite indexes and a `latest`-head marker table for the definition catalog remain deferred until production profiling justifies them (today's group-max join uses an index-only scan over `(id, version)`). The Postgres startup migration advisory lease (`ISchemaBootstrapCoordinator`) is proven at the lock-primitive level but has no live two-host startup contention test yet.
- **Test-proven, not yet workload-proven**: Validated thoroughly by integration, contract, durable, and Playwright UI suites, awaiting its first live production workload in Dojo.

---

## Retired / Resolved Items (Previously Carried Here)

Recorded briefly so older ADR and spec cross-references remain easy to trace:

- **Newtonsoft.Json split & numeric routing enums** → Resolved by ADR-0035 (#61): first-party engine and service standardized on `System.Text.Json`, `JsonObject`, global `camelCase`, and strict string-only enums by design (numeric routing enums are intentionally disallowed, not deferred).
- **Mongo durable statechart coverage gap** → Resolved (#38, #62, #63): `Shokunin.Statecharts.Durable.Tests` runs against both Postgres and Mongo, and the QueueConsumer stall / cursor / BSON schema issues were fixed.
- **TypeScript client missing bearer auth & `EntityResponse.data` typed as `void | null`** → Resolved (#61, #71): `FastEndpoints.OpenApi 9.0.0` emits proper nullable/object schemas and `@satish-krishna/shokunin-client` ships `createShokuninClient({ baseUrl, getAccessToken })`.
- **Statechart runtime split lifecycle (`WorkflowsInitializer` coupling, [#54](https://github.com/satish-krishna/shokunin/issues/54))** → Resolved by ADR-0036 (#71): `ShokuninRuntimeHostedService` in `Shokunin.Hosting` owns both WorkflowCore and statechart lifecycle startup.
- **`FastEndpoints.Swagger` parameterless GET bug ([#24](https://github.com/satish-krishna/shokunin/issues/24))** → Retired by ADR-0035 (#61): `FastEndpoints.Swagger` (NSwag) was removed and replaced by `FastEndpoints.OpenApi 9.0.0` (`Microsoft.AspNetCore.OpenApi`).
- **Per-entity lock flake (#26) & concurrent-events barrier flake (#50)** → Fixed and closed (#43, #62, #63).
- **Toy Kata/Triage steps in service** → Removed in #68; domain-agnosticism restored and turnkey hierarchy example extracted to [`examples/hierarchy/`](examples/hierarchy/README.md).
