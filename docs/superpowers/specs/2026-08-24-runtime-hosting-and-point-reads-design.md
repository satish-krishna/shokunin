# Runtime hosting and point reads (Slice 2) — design

- **Date:** 2026-08-24
- **Status:** Approved, not yet implemented
- **Follows:** Slice 1 (definition catalog, `2026-08-23-definition-catalog-design.md`)
- **Precedes:** Slice 3 (command intake)

## Purpose

Register the statechart runtime in `Shokunin.Host` for the first time, and give a caller three HTTP operations over statechart entities: create one, read one, read its transition history.

Slice 1 built the definition catalog but never connected it to the runtime. The statechart runtime is still single-definition — `StatechartDispatcher`, `ApplyTransitionStep`, and `EnterStateStep` each take one injected `StatechartDefinition` — so nothing in the repo can run two statecharts at once, and nothing can run a definition that arrived at runtime. This slice closes that gap and makes an entity pin the definition version it was created against, which is the contract ADR-0031 recorded and deliberately left for this slice to build against.

## Scope

In scope: definition resolution in the engine, the pin on `EntityInstance`, host registration of the statechart runtime, a provider-selectable composition root, and three endpoints.

Out of scope, each deferred to a named place rather than dropped:

- `POST /v1/entities/{id}/events` — Slice 3. No HTTP event dispatch exists after this slice; the end-to-end test dispatches in-process through `IStatechartDispatcher`.
- Entity listing, paging, and filtering — Slice 4, with `IEntityQuery`.
- `GetInstanceStatusEndpoint`'s provider-specific exception catch. ROADMAP predicted `GET /v1/entities/{id}` would inherit this problem. It does not: `IEntityStore.Load` returns `null` for an unknown id on every provider, and `Create` maps a duplicate to `ConcurrencyException` on every provider. The catch is confined to workflow-core's own instance store, which this slice does not touch.
- `TransitionDocument`, which keeps its `[BsonId]` `PseudoKey` per ADR-0030.

## Decisions

### Definition resolution: an engine-owned compiled catalog over a narrow text port

`Shokunin.Statecharts` gains two types in `Definition/`:

```csharp
public interface IDefinitionTextResolver
{
    Task<string?> Resolve(string definitionId, int version, CancellationToken ct);
}

public sealed record CompiledStatechart(
    StatechartDefinition Definition,
    TransitionResolver Resolver,
    DataSchemaValidator Validator);
```

`StatechartCatalog` is a singleton wrapping the resolver with a `ConcurrentDictionary<(string, int), CompiledStatechart>`. The cache is unbounded and never invalidated, which is sound only because ADR-0031 made definition versions immutable — a version that could change under a running entity would make both the cache and the word "pinned" a lie. The code says so at the cache declaration.

The Definitions module implements `IDefinitionTextResolver` internally over its own `IDefinitionStore`, so nothing needs to be added to `Shokunin.Modules.Definitions.Contracts` for the engine's benefit and the engine never learns the catalog exists.

Rejected: returning an already-parsed `StatechartDefinition` across the module boundary, which would put the compile cache in the catalog module where the immutability invariant that justifies it is not visible. Rejected: parsing per dispatch, which pays a JSON parse and a JSON Schema compile on every transition to avoid roughly fifteen lines of cache.

### The pin lives on the entity, and only there

`EntityInstance` gains two members:

```csharp
public required string DefinitionId { get; init; }
public required int DefinitionVersion { get; init; }
```

`init`, not `set`: the pin is written once at create and is structurally incapable of drifting afterward, the same technique ADR-0031 used to make definition text immutable.

`DefinitionId`, not ROADMAP's `DefinitionType`. `EntityInstance` already carries `EntityType`, taken from the definition's own `entityType` field, and it keys the per-entity lock and every telemetry tag. Two members both meaning "type" would repeat ADR-0031's two-numbers-called-version trap one slice later. `DefinitionVersion` is unambiguously the catalog-assigned version, never the definition document's own internal `version` field.

The pin is not carried on `StateEventInput` and not stamped into workflow instance data. Both steps already load the entity; a second home for the pin is a second thing that can disagree with the first.

`EfEntityStore.Save` and `EfEntityStore.SaveWithLog` deliberately omit both columns from their `SetProperty` lists. A pin that a transition could rewrite is not a pin.

### The dispatcher and both steps resolve, rather than being constructed per definition

`StatechartDispatcher`, `ApplyTransitionStep`, and `EnterStateStep` drop `StatechartDefinition` — and `ApplyTransitionStep` additionally drops its injected `TransitionResolver` and `DataSchemaValidator` — in favor of `StatechartCatalog`, resolving from the pin on the entity they already load.

`IStatechartDispatcher.Create` grows the pin:

```csharp
Task<string> Create(string id, string definitionId, int definitionVersion, JObject data);
```

This signature and those three constructors are reached by roughly twenty files in the engine test suite. The change is mechanical and unavoidable under this design; it is the largest mechanical cost in the slice and is called out here so it is not discovered as a surprise mid-implementation.

### The initial-activity fail-fast moves from host boot to definition compile

`StatechartDispatcher`'s constructor currently rejects a definition whose non-terminal initial state declares an activity, because the durable `Create` path writes the entity and returns without launching it, leaving the entity `InProgress` with no running work. With definitions arriving at runtime there is no boot at which to make that check, so it moves into `StatechartCatalog`'s compile step.

This is a better placement than the one it replaces. Today one bad definition fails the entire host's boot; after this it fails exactly the entities that use it, at first resolution, with the same message. The compile step also rejects a definition with an empty `entityType`.

The check stays out of `StatechartLoader`: the in-memory `StatechartRuntime.Create` does launch an initial activity, so the shape is legitimate there, and rejecting it at load would break a real in-memory capability.

### A third module owns the entity surface

`Shokunin.Modules.Entities`, with `Transport/` endpoints and a thin domain service. It needs no persistence project: `IEntityStore` is an engine port already wired at the composition root.

The statechart entity surface is not the workflow-core instance surface. Putting `POST /v1/entities` into `Shokunin.Modules.Workflows` would place two bounded contexts behind one module boundary that `SK0008` cannot tell apart.

`IDefinitionCatalog` gains the read member its own doc comment predicted Slice 2 would add, in the shape Slice 2 calls:

```csharp
Task<CatalogEntry?> Read(string id, int? version, CancellationToken ct);
```

A `null` version resolves the latest active version; an explicit version resolves that exact one, readable even when deprecated, because an entity pinned to a deprecated version must keep resolving for its whole life. It returns `null` rather than throwing, unlike `PublishAndRead`: this caller has a `Result` envelope to map a 404 into, and the boot seeder did not.

### What the host registers

The statechart runtime is registered at the composition root, not inside a module, for the same ADR-0021 reason provider persistence is: a module registration is auto-discovered, and auto-discovery is what lets a process that references more than one provider's assemblies wire two of something into one host.

`HostComposition.ConfigureServices` registers, in addition to what `Program.cs` already wires: `StatechartCatalog` as a singleton; `IStatechartDispatcher` as `StatechartDispatcher`; `ApplyTransitionStep` and `EnterStateStep` as transients; `IActivityLauncher` as `WorkflowActivityLauncher`; `ActivityOutcomeDispatcher`, `ActivityLifecycleSubscriber`, and `ActivitySweep`; and the lock substrate for the selected provider.

`ApplyTransitionStep` and `EnterStateStep` must be registered explicitly. `TransitionWorkflow` is hand-built rather than loader-built, so it gets none of the loader's `ValidateStepConstructible` protection: an unregistered DI-dependent step type there does not throw, it silently stalls the workflow instance forever. `TransitionWorkflow.Build()` is registered into `IWorkflowRegistry` alongside the existing `triage-workflow` registration, before `host.Start()`.

`ActivityLifecycleSubscriber.Subscribe()` and `ActivitySweep.Start()` are called at host start. Without the subscriber, a completed activity workflow never routes its outcome back into the statechart and the entity sits in its activity state forever — the end-to-end walk in this slice is precisely what would catch that, and it is the reason the walk goes as far as a real activity rather than stopping at the first human-driven hop.

`IDefinitionTextResolver` is registered by the Definitions module, since its implementation is internal to that module and reads that module's own store.

### The composition root becomes provider-selectable, and the HTTP suite runs on both providers

`Shokunin.Host` cannot boot on Mongo today. `Program.cs` calls `AddPostgresPersistence`, `AddTriagePostgresPersistence`, and `AddDefinitionsPostgresPersistence` directly, and `Shokunin.Host.csproj` references only the Postgres assemblies. That is not an oversight — `OneStoreInvariantTests` asserts it, and its remarks explain that the absence of a runtime branch is the point.

Every Mongo counterpart already exists and is unused by the host: `AddMongoPersistence`, `AddDefinitionsMongoPersistence`, `AddTriageMongoPersistence`, `AddMongoLocking`, `MongoStatechartSchemaInitializer`. Nothing needs building; the pieces need selecting.

`Shokunin.Host` gains a `HostComposition` type and a `PersistenceSelection` record (`Provider`, `ConnectionString`, `DatabaseName?`):

```csharp
static void ConfigureServices(WebApplicationBuilder builder, PersistenceSelection selection);
static Task InitializeSchema(WebApplication app, PersistenceSelection selection);
static void ConfigurePipeline(WebApplication app);
```

`Program.cs` shrinks to reading configuration and passing `Postgres`. There is no `Workflows:Provider` key and no runtime switch: production selects its provider in code, and moving production to Mongo remains a reviewed one-line edit. This keeps the change an amendment to ADR-0021's mechanism rather than a supersession of its decision — selection is still explicit, still at the composition root, still never auto-discovered, and still exactly one store per process.

Three consequences follow.

**The schema-bootstrap lease becomes conditional.** Today `Program.cs` wraps the entire `ISchemaInitializer` loop in a Postgres advisory lock built from `Workflows:ConnectionString`, and its own comment concedes that a Mongo-configured host could not acquire it at boot — a latent boot failure for any Mongo host. After this change the lease wraps the loop on the Postgres path only. Mongo runs the loop bare, which ADR-0029 already justified: `createIndexes` is idempotent and serialized server-side, so there is nothing to serialize across pods.

**The lock substrate is selected rather than constructed inline**, `AddPostgresLocking` or `AddMongoLocking`. Either way this slice points workflow-core's own host-level lock at the data store for the first time, which is ADR-0025's stated intent and which `Program.cs`'s comments currently declare out of scope. It is a deliberate act of this slice, not a side effect of needing `IEntityLock`.

**`OneStoreInvariantTests` loses part of its structural argument**, because `Shokunin.Host` will reference both providers' assemblies. This is the same defense-in-depth loss Slice 0.5 took and recorded when each owning assembly got its own `DbContext`. The test is reworded to assert that the deployed default composes Postgres, and it stays valuable: it is what catches someone reintroducing auto-discovered provider persistence.

A new configuration key, `Workflows:DatabaseName`, is read on the Mongo path only.

### Entity identity stays a domain-meaningful string, and `EntityDocument` stops using `_id`

`EntityInstance.Id` remains a client-supplied `string`. An entity id is domain-meaningful — a ticket number, a feature key — so it is a natural key, not a surrogate, and there is nothing for the domain to mint.

`EntityDocument` today declares `[BsonId] public string Id`, which makes the caller's domain string double as Mongo's `_id`. That changes:

- **No member named `Id`.** The property becomes `EntityId`, mapped `[BsonElement("entityId")]`. The driver's id convention matches on member *name*, not on the `[BsonId]` attribute, so the rename is the actual fix; leaving a member called `Id` and removing the attribute would still map it to `_id`.
- **`[BsonIgnoreExtraElements]` on the class.** With no mapped id member the server still assigns `_id`, and on deserialization the driver would otherwise throw on an element matching no property, failing every `Load`. This attribute is load-bearing, not tidiness.
- **A unique index on `entityId`**, created by `MongoStatechartSchemaInitializer` through the typed builder alongside the existing transition-log index.
- `MongoEntityStore`'s `Load` filter and its `SeqFence` filter move from `Id` to `EntityId`.

The unique index is a correctness dependency, not an optimization. `MongoEntityStore.Create` detects a duplicate by catching `MongoWriteException` with `ServerErrorCategory.DuplicateKey`, and until now `_id`'s implicit uniqueness was what that catch fired on. Without an explicit unique index on `entityId`, a duplicate create would silently succeed on Mongo and return `409` on Postgres — a divergence in behavior, not merely in error mapping.

Postgres is unchanged apart from the two pin columns: `EntityRow.Id` stays `string` with `HasMaxLength(200)`, and the migration is ordinary and additive. No primary-key surgery.

Recorded consequence, for a future decision rather than this slice: `TransitionDocument` keeps `[BsonId]` holding a domain-minted `PseudoKey` per ADR-0030, so the Mongo adapter will hold two documents that treat `_id` differently. Entities have a natural key and let the server assign an unused `_id`; transition records have a surrogate key and store it as `_id`. The distinction is principled, but it is a distinction, and it belongs in the ADR's consequences.

### The id guard

The two providers cap entity ids differently — Postgres at 200 characters by the EF mapping, Mongo by the roughly 1024-byte index-key limit on the new unique index — and a `/` in an id breaks the `/v1/entities/{id}` route. One guard in the Entities module's domain service closes both: non-empty, at most 200 characters, no `/`. The limit counts characters, not bytes, deliberately; both providers clear at 200 characters even for multi-byte UTF-8, and a later "fix" to a byte count would silently change what passes.

This is the same guard ROADMAP prescribes for definition ids, arriving here first because client-supplied entity ids make it reachable from the first request.

## The HTTP surface

All three endpoints derive from `ResultEndpoint` on versioned route literals, per ADR-0027, `SK0001`, and `SK0003`.

### POST /v1/entities

Request: `{ id, definitionId, version?, data }`.

| Condition | Result |
|---|---|
| Created | `201`, `Location: /v1/entities/{id}`, body carries `id`, `definitionId`, resolved `definitionVersion`, `entityType`, `state`, `status` |
| `id` empty, longer than 200 characters, or containing `/` | `400` |
| Definition id unknown, or `version` omitted and every version deprecated | `404` |
| Explicit `version` not found | `404` |
| Definition's kind is `Workflow`, not `Statechart` | `400` |
| `data` fails the definition's `dataSchema` | `400` |
| Definition's non-terminal initial state declares an activity | `400` |
| `id` already exists (`ConcurrencyException` on either provider) | `409` |

The response always echoes the resolved version, so a caller who omitted it never has to guess what it got.

### GET /v1/entities/{id}

`200` with `id`, `entityType`, `definitionId`, `definitionVersion`, `state`, `status`, `seq`, `data`, `closedAt`; `404` when `Load` returns `null`. No provider-specific exception handling on either provider.

### GET /v1/entities/{id}/transitions

`200` with the entity's `TransitionRecord` list in `Seq` order; `404` when the entity does not exist.

The existence check is required rather than incidental. `IEntityStore.Log` returns an empty list for an unknown entity on every provider, so without a `Load` guard an unknown id would return `200 []` — quietly asserting that the entity exists and has no history.

## Testing

Provider parity is proven at two levels, because the two levels fail differently.

**Store level, all three providers.** `EntityStoreContractTests` already runs `IEntityStore` against Mongo, EF, and in-memory. It gains two facts: the pin round-trips through a create-then-load, and a duplicate create throws `ConcurrencyException`.

The duplicate-create fact must be mutation-checked before it is trusted, the way ADR-0030 mutation-checked its own ordering fact: drop the Mongo unique index, confirm the fact fails, restore it. That fact is the only thing standing between this design and a silent Mongo duplicate, and a contract test nobody has watched fail is a contract test nobody has verified.

**HTTP level, both providers.** A `MongoAppFactory` joins `SkeletonAppFactory`, both composing through `HostComposition`. The Postgres factory keeps booting the real `Program` through process environment variables, for the eager-configuration reasons its own remarks document. The Mongo factory builds its `WebApplicationBuilder` in-process with `UseTestServer()` and passes a `PersistenceSelection` directly, so it needs no environment variables at all and does not add a second instance of the process-global env-var hazard `SkeletonAppFactory` warns about.

The entity endpoint tests are one shared abstract suite with a concrete subclass per factory — the pattern `DefinitionStoreContractTests` with `MongoDefinitionStoreTests` and `PostgresDefinitionStoreTests` already establishes, lifted from the store level to the HTTP level.

**The end-to-end walk, on both providers.** Publish `feature.statechart.json` through `POST /v1/definitions`; `POST /v1/entities` against it; `GET` the entity and see `plan` / `WaitingOnHuman` with the pin echoed; dispatch `prd.approved` in-process through `IStatechartDispatcher`; `GET /transitions` and see the hop.

The host boot-seeds no statechart. `feature.statechart.json` arrives over HTTP, in the test, which is what proves definition resolution against a definition that was not present at boot. Its `build-wf`, `test-wf`, and `deploy-wf` activities are registered as stub workflow definitions **in the test host only**. This matters: `EnterStateStep` launches the target state's activity *after* `ApplyTransitionStep` has already committed the write, and both steps are `ErrorBehavior = Terminate`, so an unregistered activity id would leave the entity persisted in `build` with status `InProgress` and nothing running — a silent stall. Keeping the fixture and its stubs out of the deployed host means that failure mode cannot ship.

**The pinning test.** Create an entity against version 1; publish materially different text for the same definition id, minting version 2; confirm the entity still reports `definitionVersion` 1 and still transitions according to version 1's text. This is the test that proves ADR-0031's central contract is real in code rather than only in prose.

**Other coverage.** `StatechartCatalog` unit tests for the cache hit and for the initial-activity rejection. Any completion poll these tests add uses `TestTimeouts.ToFinish(...)` and scales with `SHOKUNIN_TEST_TIMEOUT_SCALE`; a window asserting that something did NOT happen must not scale, per the classification rule in `CLAUDE.md`.

`bun run codegen` is run against a live Postgres and its output committed, or CI's `codegen-drift` job fails the pull request.

## ADR

One ADR, `docs/adr/0032-statechart-runtime-hosting.md`, recording: definition resolution and the immutability-justified cache; the pin and its `init`-only shape; the compile-time relocation of the initial-activity fail-fast; the provider-selectable composition root as an amendment to ADR-0021's mechanism; the conditional schema lease and the deliberate adoption of ADR-0025's lock substrate; `EntityDocument` moving off `_id`, with the natural-key reasoning and the resulting asymmetry with `TransitionDocument` recorded as a consequence; and the entity id guard.

## Open edges

- Nothing dispatches events over HTTP after this slice. An entity created through the API can only be advanced in-process, which is Slice 3's whole subject.
- The Mongo document-type retrofit stays half done. `EntityInstance` and `TransitionRecord` are still mapped by translation, and a domain property rename on `EntityInstance` remains detectable only through `EntityDocument`'s explicit element names, which this slice extends rather than completes.
- Two hosts racing the schema lease is still reasoned rather than tested, unchanged from ADR-0029.
