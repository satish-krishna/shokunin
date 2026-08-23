# Definition catalog (Slice 1) — design

- **Date:** 2026-08-23
- **Status:** Approved, blocked on Slice 0.5
- **Follows:** Slice 0.5 (provider-owned schema, `2026-08-23-provider-owned-schema-design.md`)
- **Precedes:** Slice 2 (runtime hosting and point reads)

## What this slice is

List, read, publish, and deprecate workflow and statechart definitions over HTTP, so a caller can discover what is deployable before asking to run it.

Definitions are immutable and versioned. An entity pins the definition version it was created against and keeps running that pinned text for its whole life, never a later edit to the same definition id. Slice 2 depends on that contract, which is why it is recorded in an ADR here rather than left as roadmap prose.

## Starting state

There is no definition storage of any kind today. `WorkflowsInitializer.StartAsync` reads `triage-workflow.json` out of its own assembly as an embedded resource and registers it directly into `IWorkflowRegistry`. `StatechartLoader.Load(string json)` has no caller anywhere under `service/`. `grep` for `DefinitionVersion` across engine and service returns nothing — the pinning semantics are settled as prose, not as code.

Worth knowing before Slice 2 rather than during it: **the statechart runtime is single-definition today.** `StatechartDispatcher`, `ApplyTransitionStep`, `EnterStateStep`, and `StatechartRuntime` each take one injected `StatechartDefinition`. Slice 2's "definition resolution" is therefore a larger change than the roadmap sentence suggests, and this catalog is only half of what it needs.

## Decisions

1. **Definitions are their own module.** `Shokunin.Modules.Definitions` carries `Domain/` and `Transport/` in one assembly; per-provider persistence lives in sibling adapter assemblies. There is no `Application/` layer. A catalog serves statecharts, entities, and whatever follows — folding it into `Shokunin.Modules.Workflows` would make that module the junk drawer ADR-0021 warns about, one folder at a time.
2. **This is module number two**, which is the trigger ADR-0028 named for the cross-module analyzer rule: "the day a second `Shokunin.Modules.*` assembly is added to the solution, this ADR's gap becomes real and the rule should land alongside it, not after." `SK0007` lands in this slice.
3. **Update means a new version; delete means soft deprecation.** No operation mutates stored definition text. `DELETE` flips a status flag: the version stops appearing in the default listing and cannot be pinned by new entities, while remaining readable forever so an in-flight entity pinned to it keeps resolving. A hard delete would strand pinned entities and fail at dispatch time, far from the delete that caused it.
4. **Publish validates through the real loaders.** A definition that cannot load never enters the store, so a successful `GET` always returns something loadable. The alternative pushes the failure into Slice 2's runtime, where it surfaces as a dispatch fault instead of a `400`.
5. **The port lives in the service, not the engine.** The catalog carries service concerns — CRUD, deprecation status, publishing actor, HTTP-shaped errors — and ADR-0001 puts those under `service/`. The cost is explicit: Slice 2 needs a narrow, read-only `IDefinitionResolver` in the engine (`(id, version) → text`), implemented in the module over this catalog. Two abstractions, each correctly placed, rather than one that drags publish-audit semantics into a provider-agnostic library.
6. **The Workflows module seeds through the catalog.** `WorkflowsInitializer` publishes its embedded `triage-workflow.json` through `Shokunin.Modules.Definitions.Contracts` and registers from what it reads back. Otherwise the catalog is decorative until Slice 2 and nothing proves the versioning works.

## Assemblies

| Assembly | Contents |
|---|---|
| `Shokunin.Modules.Definitions` | `Domain/` (port, records, `DefinitionPublisher`), `Transport/` (five endpoints), `DefinitionsModule` |
| `Shokunin.Modules.Definitions.Contracts` | The narrow cross-module surface: publish and read. Deprecation, listing, and actors do not leak out |
| `Shokunin.Modules.Definitions.Persistence.Postgres` | `DefinitionsDbContext`, `DefinitionRow`, migrations, `ISchemaInitializer` |
| `Shokunin.Modules.Definitions.Persistence.Mongo` | `DefinitionDocument`, index initializer |

`ArchLayers.txt` needs no edit. Its patterns are wildcarded on the layer segment (`*.Domain -> *.Transport`) explicitly so "one map covers every module a host ever grows without an edit." This is the first slice that proves that claim.

Neither persistence assembly may contain an `IModule` type. `ModuleDiscovery`'s filter is `StartsWith("Shokunin.Modules.") && !EndsWith(".Contracts")`, so both are loaded and scanned; they are harmless today only because the equivalent Workflows provider assemblies contain no `IModule`. An `IModule` there would register two backends into one host and break the one-store invariant.

## Model

| Field | Notes |
|---|---|
| `Id` | Caller-supplied slug, e.g. `triage-workflow` |
| `Version` | Store-assigned `int`, starting at 1 |
| `Type` | `workflow` or `statechart` |
| `Text` | The raw JSON, verbatim. These are the bytes Slice 2 replays for a pinned entity |
| `ContentHash` | SHA-256 of `Text` |
| `Status` | `active` or `deprecated` |
| `CreatedUtc`, `CreatedBy` | `CreatedBy` comes from `ICurrentUser.Actor`, never from the request body |

Immutability is enforced structurally: no operation on the port mutates `Text`.

## Port

In `Domain/`, shaped by what the module does rather than by what a query language can express — `create-domain-service`'s "not `IRepository<T>`":

```csharp
Task<Result<DefinitionRecord>>         Publish(DefinitionDraft draft, CancellationToken ct);
Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct);
Task<Result<DefinitionRecord>>         Latest(string id, CancellationToken ct);
Task<Result<DefinitionRecord>>         Get(string id, int version, CancellationToken ct);
Task<Result<Unit>>                     Deprecate(string id, int version, CancellationToken ct);
```

### Version assignment is arbitrated by the store, not by a pre-check

Two concurrent publishes for the same id both compute `max + 1` and both try to write version 4. A check-then-act guard races, and `create-domain-service` bans it outright.

So a **unique index on `(id, version)`** is the arbiter: the write either succeeds or violates the index, and a violation triggers a bounded recompute-and-retry before returning `Error.Conflict`. Postgres translates the violation through the existing `NpgsqlUniqueViolationClassifier`; Mongo needs an equivalent classifier for duplicate-key `11000`, which does not exist yet and is new work in this slice.

This is the reason Slice 0.5 exists. On the current `EnsureCreated` regime that index would silently not be created on any pre-existing database, and every test would still pass.

### Publish is content-hash idempotent against the latest version

Same `Type` and `Text` as the current latest returns `200` with the existing version and writes nothing. Different content returns `201` with version `N + 1`.

This is not gold-plating. Without it, the boot seeder in decision 6 mints an identical new version on every single process start.

## Endpoints

| Verb | Route | Behavior |
|---|---|---|
| `POST` | `/v1/definitions` | Validates through the real loader by `type`. `201` with `Location`, `200` on hash match, `400` carrying the loader's message |
| `GET` | `/v1/definitions` | Latest active version per id. Filters: `?type=`, `?includeDeprecated=` |
| `GET` | `/v1/definitions/{id}` | Latest active version, full text. `404` when none |
| `GET` | `/v1/definitions/{id}/versions/{version}` | Exact version, readable even when deprecated |
| `DELETE` | `/v1/definitions/{id}/versions/{version}` | Soft deprecation. `404` when absent, idempotent when already deprecated |

Five endpoints, not the four the chassis design estimated. That estimate predates the decision to make `DELETE` a real soft-deprecate endpoint.

**Issue #24 does not apply here.** The `FastEndpoints.Swagger` `NotSupportedException` requires a request DTO with zero public properties; `GET /v1/definitions` has `type` and `includeDeprecated`, so it builds. The roadmap predicts this slice is the first to hit that trap. It is wrong, and the issue should be updated rather than an unnecessary `ExcludeFromDescription()` added.

## Layering

`DefinitionPublisher` lives in `Domain/` as a domain service, since `Application/` stays empty. It has two callers — the `POST` endpoint and the startup seeder — which is what justifies it existing at all rather than inlining the logic into the endpoint. It validates by discriminator through `ShokuninDefinitionLoader.Load` or `StatechartLoader.Load`, and translates a throw into `Error.Validation`.

`Domain` may reference the engine loaders: the layer map forbids `*.Domain -> *.Application`, `*.Transport`, and `*.Infrastructure`, and the engine assemblies are none of those.

## SK0007

A `Shokunin.Modules.X` assembly may reference `Shokunin.Modules.Y` only through `Shokunin.Modules.Y.Contracts`.

**The trap to avoid:** a naive "assembly A references assembly B" prefix rule fires on every provider adapter. `Shokunin.Modules.Definitions.Persistence.Postgres` references `Shokunin.Modules.Definitions` to see the port, and that is a sub-assembly of the *same* module, not a cross-module reach. Module identity resolves as the longest `Shokunin.Modules.<Name>` prefix, and everything beneath it is internal. Without that, the rule red-lights four legitimate assemblies on its first build.

Implementation follows `LayerDependencyAnalyzer`, which already works off the semantic model per syntax node using the compilation's assembly name and the resolved type's namespace. Diagnostics carry `NotConfigurable`, like every other rule in the set.

ADR-0028 gains a note recording that its stated trigger fired and the rule landed.

## Testing

- **`DefinitionStoreContractTests`** — one abstract suite, Postgres and Mongo subclasses against real backends. Includes a concurrent-publish test proving the race is arbitrated by the unique index rather than by a pre-check, and a deprecated-still-readable test.
- **`DefinitionPublisher` unit tests** — loader rejection produces `Error.Validation`; identical content returns the existing version; changed content increments.
- **Integration tests through `SkeletonAppFactory`** — all five endpoints, plus the seeded `triage-workflow` appearing in the catalog after boot and not gaining a second version on a second boot.
- **Analyzer tests for `SK0007`** — including the false-positive case: a provider adapter referencing its own module's port must stay green.
- **`TriageWorkflowTests` continues to pass unchanged**, proving the seeder rewiring did not disturb the spine.
- Full suite: `dotnet test Shokunin.sln -maxcpucount:1`. Analyzers: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`.

Any new bounded poll in these integration tests needs `TestTimeouts.ToFinish(...)` treatment, and the classification rule in `CLAUDE.md` governs which waits scale and which must not.

## ADR-0029

Records the immutable-versioned catalog, soft deprecation, and the pin-for-life contract. Slice 2 builds directly on all three, and a decision Slice 2 depends on should not live only in a spec file.

## Codegen

`docker compose up -d && bun run codegen`, then commit `tools/codegen/openapi.json` and `clients/typescript/`, or CI's `codegen-drift` job fails the pull request.

Known and accepted: a free-form JSON field typed as `JsonElement?` generates a schema with no `type` keyword, so the TypeScript client types definition text as `void | null`. The wire format is correct; only the generated type is not. Pre-existing, tracked, not fixed here.

## Out of scope

- `IDefinitionResolver` and per-entity definition resolution in the engine. Slice 2.
- Making the statechart runtime multi-definition. Slice 2, and larger than it sounds.
- Authentication and authorization on publish and deprecate. Every endpoint is `AllowAnonymous()` until the auth slice, matching the rest of the service.
- Paging on `GET /v1/definitions`. Keyset paging arrives with `IEntityQuery` in Slice 4; the catalog is small enough that inventing a second paging idiom here would be the wrong bet.
