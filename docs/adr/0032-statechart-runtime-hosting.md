# 32. Statechart runtime hosting: definition resolution, entity pinning, and a provider-selectable host

Status: accepted

## Context

Slice 1 built the definition catalog but never connected it to the runtime. `StatechartDispatcher`, `ApplyTransitionStep`, and `EnterStateStep` each took one constructor-injected `StatechartDefinition`, so nothing in the repo could run two statecharts at once, and nothing could run a definition that arrived at runtime rather than at process start. `Shokunin.Host` had never registered the statechart runtime at all: no `IStatechartDispatcher`, no entity lock, no activity spine. ADR-0031 recorded the pin-for-life contract this slice was reserved to build against, and deliberately left the runtime side of it undone.

The host also could not boot on Mongo. `Program.cs` called `AddPostgresPersistence`, `AddTriagePostgresPersistence`, and `AddDefinitionsPostgresPersistence` directly, and `Shokunin.Host.csproj` referenced only the Postgres assemblies — not an oversight, `OneStoreInvariantTests` asserted the absence of a runtime branch as the point. Every Mongo counterpart already existed and was unused by the host.

This slice closes both gaps: it registers the statechart runtime in `Shokunin.Host` for the first time and gives a caller three HTTP operations over statechart entities — create one, read one, read its transition history.

## Decisions

### Definition resolution: an engine-owned compiled catalog over a narrow text port

`Shokunin.Statecharts` gains `IDefinitionTextResolver` (`(definitionId, version) -> string?`) and `StatechartCatalog`, a singleton wrapping the resolver with a `ConcurrentDictionary<(string, int), CompiledStatechart>`. The cache is unbounded and never invalidated. That is sound only because ADR-0031 made stored definition versions immutable: a given `(id, version)` can never denote different text than it did on first resolution. If that invariant is ever relaxed, this cache becomes a correctness bug rather than an optimization, and the code says so at the cache declaration rather than leaving the reasoning to be reconstructed later.

The Definitions module implements `IDefinitionTextResolver` internally over its own `IDefinitionStore`. Nothing was added to `Shokunin.Modules.Definitions.Contracts` for the engine's benefit, and the engine never learns the catalog exists — it only sees a narrow text-resolution port, which is exactly the shape ADR-0031 named as the cost Slice 2 would have to pay for keeping the catalog port in the service rather than the engine (ADR-0001).

Rejected: returning an already-parsed `StatechartDefinition` across the module boundary, which would put the compile cache in the catalog module where the immutability invariant that justifies it is not visible. Rejected: parsing per dispatch, which pays a JSON parse and a JSON Schema compile on every transition to avoid roughly fifteen lines of cache.

### The pin lives on the entity, and only there

`EntityInstance` gains `DefinitionId` (`string`) and `DefinitionVersion` (`int`), both `required` and `init`-only. `init`, not `set`: the pin is written once at create and is structurally incapable of drifting afterward — the same technique ADR-0031 used to make definition text immutable.

The member is named `DefinitionId`, not `DefinitionType`. `EntityInstance` already carries `EntityType`, taken from the definition's own `entityType` field, and it keys the per-entity lock and every telemetry tag. Two members both meaning "type" would repeat ADR-0031's two-numbers-called-version trap one slice later — `DefinitionVersion` is unambiguously the catalog-assigned version, never the statechart document's own internal `version` field.

The pin is not carried on `StateEventInput` and not stamped into workflow instance data. Both `ApplyTransitionStep` and `EnterStateStep` already load the entity, and a second home for the pin is a second thing that can disagree with the first. `EfEntityStore.Save` and `EfEntityStore.SaveWithLog` deliberately omit both columns from their `SetProperty` lists: a pin that a transition could rewrite is not a pin.

### The dispatcher and both steps resolve, rather than being constructed per definition

`StatechartDispatcher`, `ApplyTransitionStep`, and `EnterStateStep` drop their constructor-injected `StatechartDefinition` (and, for `ApplyTransitionStep`, its injected `TransitionResolver` and `DataSchemaValidator`) in favor of `StatechartCatalog`, resolved from the pin on the entity they already load. `IStatechartDispatcher.Create` grows the pin: `Task<string> Create(string id, string definitionId, int definitionVersion, JObject data)`.

### The initial-activity fail-fast moves from host boot to definition compile

`StatechartDispatcher`'s constructor used to reject a definition whose non-terminal initial state declares an activity, because the durable `Create` path writes the entity and returns without launching it, leaving the entity `InProgress` with no running work. With definitions arriving at runtime there is no boot at which to make that check, so it moved into `StatechartCatalog`'s compile step (`StatechartCatalog.Compile`).

This is a better placement than the one it replaced, not merely a forced relocation. Today one bad definition fails only the entities that use it, at first resolution, with the same message it always carried — where it previously failed the entire host's boot. The check stays out of `StatechartLoader` deliberately: the in-memory `StatechartRuntime.Create` does launch an initial activity, so the shape is legitimate there, and rejecting it at load would remove a real in-memory capability.

### The provider-selectable composition root: an amendment to ADR-0021's mechanism, not a supersession of its decision

`Shokunin.Host` gained `HostComposition` (`ConfigureServices`, `InitializeSchema`, `ConfigurePipeline`) and a `PersistenceSelection` record (`Provider`, `ConnectionString`, `DatabaseName?`). `Program.cs` shrank to reading configuration and passing `PersistenceProvider.Postgres`. There is no `Workflows:Provider` key and no runtime switch: production still selects its provider in code, at one composition root, and moving production to Mongo remains a reviewed one-line edit.

ADR-0021's decision was never "the host is hardcoded to Postgres" — it was "selection is explicit, in code, at a composition root, never auto-discovered, one store per process." That decision is unchanged. What changed is the mechanism carrying it: a branch in `HostComposition.AddPersistence` selects which whole-stack registration runs, instead of `Program.cs` calling exactly one set of `Add*` methods with no branch at all. This is an amendment to the mechanism, made so the same deployable can compose either provider under test, not a reversal of the invariant.

Every Mongo counterpart the branch calls already existed and was unused by the host before this slice: `AddMongoPersistence`, `AddDefinitionsMongoPersistence`, `AddTriageMongoPersistence`, `AddMongoLocking`, `MongoStatechartSchemaInitializer`. Nothing needed building; the pieces needed selecting.

### The schema-bootstrap lease becomes Postgres-only

Before this slice, `Program.cs` wrapped the entire `ISchemaInitializer` loop in a Postgres advisory lock built from `Workflows:ConnectionString`, with its own comment conceding that a Mongo-configured host could not acquire it at boot — a latent boot failure for any Mongo host. `HostComposition.InitializeSchema` now wraps the loop on the Postgres branch only; the Mongo branch runs the loop bare. ADR-0029 already justified this: `createIndexes` is idempotent and serialized server-side, so there is nothing to serialize across pods on Mongo.

### The lock substrate is selected, deliberately, not as a side effect

`HostComposition.AddPersistence` calls `AddPostgresLocking` or `AddMongoLocking` on the matching branch. Either call points workflow-core's own host-level lock, and the statechart per-entity lock, at the selected data store for the first time — which is ADR-0025's stated intent, and which `Program.cs`'s own prior comments declared out of scope. This slice adopts that substrate as a deliberate act, driven by needing `IEntityLock` to dispatch statechart transitions correctly, not as an incidental consequence of wiring persistence.

### `EntityDocument` moves off Mongo's `_id`

`EntityInstance.Id` remains a client-supplied `string` — an entity id is domain-meaningful (a ticket number, a feature key), so it is a natural key, and there is nothing for the domain to mint the way ADR-0030 mints a `PseudoKey` for a surrogate-keyed record.

`EntityDocument` previously declared `[BsonId] public string Id`, making the caller's domain string double as Mongo's `_id`. This slice:

- Renames the member to `EntityId`, mapped `[BsonElement("entityId")]`. The MongoDB C# driver's `IdMemberConvention` matches on member *name*, not on the presence of `[BsonId]` — removing the attribute while leaving a member named `Id` would still map it onto `_id`. The rename is the actual fix.
- Adds `[BsonIgnoreExtraElements]` to the class. With no mapped id member, the server still assigns its own `_id`, and without this attribute the driver would throw on deserialization at the unmapped `_id` element, failing every `Load`. This attribute is load-bearing, not tidiness.
- Adds a unique index on `entityId`, created by `MongoStatechartSchemaInitializer` through the typed builder alongside the existing transition-log index.
- Moves `MongoEntityStore`'s `Load` filter and its `SeqFence` filter from `Id` to `EntityId`.

The unique index is a correctness dependency, not an optimization. `MongoEntityStore.Create` detects a duplicate by catching `MongoWriteException` with `ServerErrorCategory.DuplicateKey`, and until this change `_id`'s own implicit uniqueness was what that catch fired on. Without an explicit unique index on `entityId`, a duplicate create would silently succeed on Mongo and return `409` on Postgres — a divergence in behavior, not merely in error mapping. `EntityStoreContractTests`' `Create_rejects_a_duplicate_id` is the fact that proves the index does its job, and it was mutation-checked: with the index dropped, the fact failed with "Expected a `ConcurrencyException` to be thrown, but no exception was thrown"; restored, it passed.

Postgres is unchanged apart from the two new pin columns: `EntityRow.Id` stays `string` with `HasMaxLength(200)`, and the migration is ordinary and additive.

### The entity id guard

The two providers cap entity ids differently — Postgres at 200 characters through the EF mapping, Mongo by the roughly 1024-byte index-key limit on the new unique index — and a `/` in an id breaks the `/v1/entities/{id}` route. `Shokunin.Modules.Entities.Domain.EntityId.Validate` closes both with one guard: non-empty, at most 200 characters, no `/`. The limit counts characters, not bytes, deliberately: both providers clear at 200 characters even for multi-byte UTF-8, and a later "fix" to a byte count would silently change what passes.

ROADMAP had prescribed this same guard for definition ids, expecting it to land in Slice 4. It landed here instead, in Slice 1's own terms extended to entities: client-supplied entity ids make the Postgres-200-characters-versus-Mongo-index-key divergence reachable from the very first `POST /v1/entities` request, where a definition id's equivalent hazard was not yet reachable from anywhere in Slice 1's surface.

### The transition-workflow data type

`TransitionWorkflow.Build()` declared `DataType = typeof(StateEventInput)`, a POCO. The Mongo adapter's `ObjectAsJObjectSerializer` amends `WorkflowInstance.Data`'s Bson serializer to one that throws `NotSupportedException` for any non-`JObject` value, deliberately, because ADR-0003 states workflow data is always `JObject`. Every statechart dispatch on Mongo therefore died inside `RunWorkflowSync` -> `MongoPersistenceProvider.CreateNewWorkflow`.

This survived undetected for the entire life of the durable statechart engine because `engine/tests/Shokunin.Statecharts.Durable.Tests` has no Mongo fixture — the durable runtime had only ever been exercised on Postgres, where EF stores `Data` as a JSON blob Json.NET round-trips natively, so a POCO passes silently. It was found by this slice's Mongo end-to-end walk (`MongoStatechartWalkTests`), which is the first thing in the repo to dispatch a statechart event against a real Mongo backend.

The fix is in `TransitionWorkflow` and `StateEventInput`, not in the Mongo adapter. The two sibling escalation workflows (`EscalationTimerWorkflow`, `EscalationBridgeWorkflow`) already carried `JObject` workflow data; `TransitionWorkflow` was the outlier, not the rule, and relaxing `ObjectAsJObjectSerializer` to accept a POCO would destroy the invariant that class exists to enforce. `StateEventInput.Seed(entityId, type, payload, by)` now returns the `JObject` directly, so no `StateEventInput` instance exists at the one production call site that starts the workflow (`StatechartDispatcher.Dispatch`), closing the ergonomic slip that made the original mistake easy to make — though not making it impossible to compile: a reference type always converts to `object`, so a deliberately-constructed `StateEventInput` instance handed to `RunWorkflowSync` by a future caller would still build. What is closed is the accidental path; what remains requires deliberately wrapping a `JObject` in a view and passing the wrapper instead of the thing it wraps, which no production call site does.

The Mongo adapter was not changed. It was correct; `TransitionWorkflow` was not.

## 2026-08-27 note (issue #30: `StateEventInput` is a serialized POCO, not a view)

The paragraph above describes `StateEventInput` as a view wrapping the live instance `JObject`. That is no longer the shape. `StateEventInput` is now a plain POCO with `[JsonProperty]`-named members, serialized to a `JObject` at the dispatch boundary by `Seed` and deserialized back out inside each step body by `From`. The wire shape is unchanged and ADR-0003 is untouched: workflow data is still a `JObject`, `TransitionWorkflow.DataType` is still `typeof(JObject)`, and the Mongo adapter was again not modified.

**The tradeoff this shape buys, and the guard that pays for it.** `From` hands each step body a DETACHED copy, where the old view mutated the live instance data in place. Two members ride that data as hand-offs — `PostWriteSeq` (`ApplyTransitionStep` to `EnterStateStep`, across the ADR-0014 split-step's persistence boundary) and `Outcome` (`ApplyTransitionStep` to `StatechartDispatcher`, read off the completed instance) — and on a detached copy a write to either is lost unless it lands back on `ctx.Workflow.Data`. Neither member therefore has an accessible setter. `StateEventInput.Complete(ctx, outcome, postWriteSeq)` is the only writer in the process, it always performs the write-back, and it returns the step's `ExecutionResult`, so a step body cannot reach a verdict except through the call that persists it. "Set the verdict, forget to save" is not a discipline problem here; it is unrepresentable.

The guard was verified by observation, not by assertion: deleting the single write-back line inside `Complete` fails 20+ facts across `Shokunin.Statecharts.Durable.Tests`, including all four `Complete`-dependent unit facts, `DurableTransitionTests.One_durable_transition_applies_writes_and_launches_the_activity_on_postgres`, and `DispatchTelemetryTests.Dispatch_marks_the_span_error_when_the_transition_terminates`, which reports the `Outcome` channel going silently wrong as `Expected statechart.outcome to be "error", but found "transitioned"`. Restoring the line returns the suite to green.

**Two secondary facts.** `Outcome` is persisted through a private `OutcomeName` string rather than an enum converter, deliberately: an unrecognized name must degrade to `null` — and thence to `DispatchOutcome.Error` at `StatechartDispatcher`'s existing fallback — rather than throw out of a dispatch call and turn a soft degrade into a failed command. And `From` now names a missing `entityId`/`type` at the read (`Transition workflow instance data is missing required member 'entityId'`), closing the flagged rough edge where a malformed instance surfaced as a `NullReferenceException` at an arbitrary later use site.

**A recorded disagreement.** The case for this change, as issue #30 argued it, rested partly on gaining compile-time member names — which the view shape already had, since it exposed the same six typed properties and confined the string literals to the same one file. The remaining gains were an aesthetic separation and the named-error fix, and the latter was independently reachable inside the view without introducing a detached-copy hand-off at all. The judgement recorded here is that the trade is close to neutral and was arguably a small net cost: it converted a hand-off that was structurally impossible to lose into one that is safe only because of the setter-free `Complete` guard above. The change was made deliberately with that cost understood, and stands.

## Consequences

**`TransitionDocument` keeps `[BsonId]` holding a domain-minted `PseudoKey`** per ADR-0030, so the Mongo adapter now holds two documents that treat `_id` differently in the same collection family: `EntityDocument` has a natural key and lets the server assign an `_id` nothing reads, while `TransitionDocument` has a surrogate key and stores it as `_id`. The distinction is principled — an entity id is domain-meaningful and a transition record's key is not — but it is a distinction, not a uniform rule, and a reader comparing the two document types side by side will notice the asymmetry before they notice the reasoning behind it.

**A recorded disagreement, not relitigated here:** leaving `_id` driver-generated on `EntityDocument` means the store assigns a value nothing in this codebase ever reads. `SK0007` cannot see this as a violation, because the rule's jurisdiction is a persisted member typed `MongoDB.Bson.ObjectId` or a store-assigned-identity API call — the shape it would need to catch here is a *missing* member, which is not a shape `SK0007` was built to recognize. The decision to accept an unread server-assigned `_id` in exchange for a natural, domain-meaningful key was made deliberately, on the reasoning above, and stands as a plain cost rather than a defect to fix.

**`OneStoreInvariantTests` lost part of its structural argument.** Its old proof rested on `Shokunin.Host` referencing only the Postgres provider assemblies, making the Mongo implementations structurally unreachable. That is no longer true: the host now references both providers' assemblies so `HostComposition` can compose either one. The test was reworded to assert that the deployed default composes Postgres — it still resolves `IEntityStore` and `ITriageDecisionStore` from a booted `SkeletonAppFactory` and asserts their concrete types — and it still catches a real regression: an `IModule` reintroducing auto-discovered provider persistence would wire two backends into the process the moment both providers' assemblies sit in one `DependencyContext`, which is exactly what explicit composition-root selection exists to prevent. What it can no longer prove is that the Mongo path is unreachable, only that it is not the one selected by default.

**The `entityId` unique index is a one-way door for any pre-existing Mongo deployment.** `MongoStatechartSchemaInitializer` creates a UNIQUE index on `entityId`, and every document written before this slice stored the entity id as `_id` with no `entityId` member at all. On such a collection the index cannot be created: the second document collides with the first on a missing (null) key, and boot fails. This costs nothing today, because Mongo has never been a deployed target and the index is created against collections this code wrote — but the day one exists, moving it onto this code needs a data migration that backfills `entityId` from `_id` on every existing document BEFORE the initializer runs, not a code change. Recorded here rather than left to be discovered at a failed boot.

**The pin is structurally immutable on Postgres and only conventionally immutable on Mongo.** `EfEntityStore.Save` and `SaveWithLog` omit `DefinitionId` and `DefinitionVersion` from their `SetProperty` lists, so no EF update path can write them however a caller is written. `MongoEntityStore` has no equivalent structure: `ToDocument` feeds a full-document `ReplaceOne`, so the pin survives only because every call site passes back the entity it just loaded. The comment at that method argues no guard is needed because no such call site exists, which is caller discipline, not structure — a future call site that constructs an `EntityInstance` by hand and saves it would rewrite the pin on Mongo and be silently ignored on Postgres. `EntityStoreContractTests.Save_does_not_change_the_definition_pin` cannot tell the two apart, because it saves the entity it just loaded, which is exactly the discipline in question. No runtime guard was added: the asymmetry is recorded as a known divergence, and the honest fix is the explicit `EntityDocument` translation layer the next consequence already names as unfinished.

**The Mongo document-type retrofit stays half done.** `EntityInstance` and `TransitionRecord` are still mapped directly by the driver rather than through an explicit translation layer with its own member-rename protection the way `TriageDecision`/`TriageDecisionDocument` already have — this slice extends `EntityDocument`'s explicit element names rather than completing that retrofit.

## Enforced by

The pin round-trips through a create-then-load fact in `EntityStoreContractTests`, run against Mongo and Postgres. The duplicate-create fact was mutation-checked by dropping the Mongo unique index and confirming the fact fails, then restoring it and confirming it passes — the same discipline ADR-0030 established for its own ordering fact.

`StatechartCatalogTests` covers the cache hit and the initial-activity rejection at compile time.

The end-to-end walk (`PostgresStatechartWalkTests` on Postgres, `MongoStatechartWalkTests` on Mongo) publishes `feature.statechart.json` over HTTP, creates an entity against it, reads it back with the pin echoed, dispatches an event in-process through `IStatechartDispatcher`, and reads the transition log — proving definition resolution against a definition that was not present at boot, on both providers, including the Mongo dispatch this slice's own defect made previously impossible.

The same walk proves the ACTIVITY SPINE, and it took a deliberate fix to make it do so. Its stub activities complete with no `event` member in their terminal data, so `ActivityOutcomeDispatcher.DispatchCompletion` logs a warning and returns: the walk proved that an activity was LAUNCHED and proved nothing about the outcome being routed back, and `ActivityLifecycleSubscriber.Subscribe()` could be deleted from `WorkflowsInitializer` with every integration fact still passing. `A_completed_activity_routes_its_outcome_back_and_advances_the_entity` closes that: a second stub activity emits `build.succeeded` into its terminal data, and the fact polls `GET /v1/entities/{id}` until the entity has left `build`. It was mutation-checked the same way the duplicate-create fact was — with `Subscribe()` removed, both providers failed with `Expected state to be "test" ... but "build" has a length of 5`; restored, both passed. It is the slice's only completion wait, scaled through the shared `TestTimeouts.ToFinish` helper, which moved to `engine/tests/Shokunin.TestSupport` so both the durable suite and the integration suite consume one implementation.

The pinning test creates an entity against version 1 of a definition, publishes materially different text for the same definition id (minting version 2), and confirms the entity still reports `definitionVersion` 1 and still transitions according to version 1's text — the test that proves ADR-0031's central contract is real in code, not only in prose.

## Open edges

**No HTTP event dispatch exists yet.** An entity created through the API can only be advanced in-process, through `IStatechartDispatcher` directly. `POST /v1/entities/{id}/events` is Slice 3's whole subject. **Note, 2026-08-25: the route is `POST /v1/entities/{id}/commands`, not `.../events`.** Slice 3's design found that this line and ROADMAP.md both named the route after `events` while naming the readback `/v1/commands/{id}` — two nouns for one interaction. The event stays a value inside the request, carrying this ADR's own `StateEvent`/`eventType` vocabulary; the command is the addressable attempt to apply it. A pointer correction only: nothing this ADR decided changes.

**`Shokunin.Statecharts.Durable.Tests` has no Mongo fixture.** `MongoStatechartWalkTests` is now the only thing in the repo exercising a Mongo statechart dispatch. It found the `TransitionWorkflow` defect this ADR records, and nothing else in the durable suite would catch a regression of the same shape. Adding a Mongo fixture to that suite is real follow-on work, recorded in `ROADMAP.md`.

**The statechart runtime's services are composition-root-owned; its lifecycle is not.** `HostComposition.AddStatechartRuntime` registers the services, because they bind to the provider selection and a module cannot see it. But registering `TransitionWorkflow` and the two escalation workflows, calling `ActivityLifecycleSubscriber.Subscribe()`, and starting `ActivitySweep` all live in `WorkflowsInitializer`, inside the auto-discovered `Shokunin.Modules.Workflows` — which took a project reference on `Shokunin.Statecharts` to do it. The split is defensible: all three hang off workflow-core's own host start and stop, which that module owns and nothing else in the process does. It is still a coupling nobody chose deliberately, and it means a host composed without the Workflows module would register every statechart service and start none of them: no transition workflow in the registry, no activity outcome routed back, no sweep. Registered and fully inert. The comment blocks at all three sites now say this rather than claiming the runtime is composition-root-owned end to end. Resolving it — an `IHostedService` owned alongside the registrations, ordered after workflow-core's host start — is a later slice's work, recorded in `ROADMAP.md`.

**Two hosts racing the schema-bootstrap lease is still reasoned, not tested**, unchanged from ADR-0029; this slice did not add a two-host race test.
