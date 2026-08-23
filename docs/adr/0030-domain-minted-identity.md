# 30. Identity is minted by the domain, never assigned by the store

Status: accepted

## Context

This repo's owner already published the rule this ADR adopts. "The Lazy Engineer's Blueprint, Part 5: Persistence" states it as the first decision of the Part: "The identity is a pseudo-key, a Guid the domain mints itself, not a number the database hands back." It is not a preference recorded there; it is named as the break that characterizes the default data layer, and this repo was on the wrong side of it.

The article is precise about what the default gives you and why it costs: "Identity comes for free and it comes from the store: an `int` identity column or a Mongo `ObjectId` that the database assigns on insert, the default nobody thinks to turn off." Two offenders, named explicitly, and this codebase carried one of them.

The damage is two distinct failures, and the article separates them deliberately. The first is ordering: "When the database assigns the id, you do not have it until after `SaveChanges` returns, so 'create the user, then announce it with its id' cannot fire the event until the round-trip completes, and an ordering you never chose is suddenly load-bearing." The second, which it calls the deeper cost, is the type: "an `int` or an `ObjectId` is the store's type, and it climbs out of the row into your domain model and into the events other modules consume, so the store you meant to hide is stamped on the contract everyone downstream reads. Swap the store and you have swapped everyone's id type with it."

The fix it prescribes is equally specific: the domain mints the key at construction, so `Add(entity)` receives a fully-formed entity, "id and all", and "both stores are told never to invent one (EF's `ValueGeneratedNever`, Mongo's `_id` written straight from the key)".

### What this repo was doing instead

`TransitionLogRow`, the EF row shape for a `TransitionRecord`, carried a `RowId` property mapped `ValueGeneratedOnAdd` — a Postgres auto-increment column, the exact `int` identity column the article warns about. `TransitionRecord` itself had no identity member at all, so the domain type had no id and the two providers each answered "what identifies this record" differently: EF answered with a store-assigned integer, Mongo answered with nothing, and the driver would have generated an `ObjectId` for it had `MongoEntityStore` not been ignoring extra elements to work around the missing member.

### The consequence, and why the test suite could not see it

`IEntityStore.Log(entityId)` returns an entity's transition history. One port, two providers, and until this change they ordered by different fields.

| Provider | Ordered by | What that is |
|---|---|---|
| `EfEntityStore.Log` | `RowId` | The store-assigned auto-increment, i.e. physical insertion order in this database |
| `MongoEntityStore.Log` | `Seq` | The domain's own monotonic sequence number for the entity |

Those two orders agree right up until they do not. Insertion order is a property of one database's write history; `Seq` is a property of the domain. They diverge on a replay, a backfill, a repair that appends an older hop, or any path that writes records in an order other than the one the domain assigned — and on that day one provider returns an entity's history in a different order than the other, from behind an interface whose whole purpose is that callers cannot tell which provider is underneath.

`EntityStoreContractTests` — the shared suite that exists precisely to catch a provider divergence — ran green against both. It did so honestly: **every fact in it appended records whose insertion order already matched their `Seq` order**, so the two orderings produced identical results and nothing distinguished them. A contract test only proves the cases it constructs, and the case that separates the two implementations was the one case nobody had written. That is the same fake-green shape ADR-0029 was written about, arriving by a different route: not a check that stopped running, but a check that never covered the one input where the answer differs.

Store-assigned identity is what made that divergence possible. There was no domain-owned identity to order by on the EF side, so the store's own key was the only thing available, and using it was the locally reasonable choice.

## Decision

**Identity is minted by the domain before any store sees the entity. A store writes that value down as its key and never invents one.**

`PseudoKey` is a `readonly record struct` over a `Guid`, with a `New()` factory, matching the article's shape exactly. `TransitionRecord` gains it as its first positional member, minted at every production construction site, so a record has its full identity at construction and the value is the same across every provider rather than a different store-assigned type per adapter.

**EF: `RowId` is deleted, and the primary key is the domain-minted `Guid` mapped `ValueGeneratedNever`.** `TransitionLogRow.Id` holds `TransitionRecord.Id.Value` and EF persists it as given. There is no auto-increment column left in this repo's own schema.

**Mongo: the key is stored as `[BsonId]` with `BsonGuidRepresentation.Standard`, not an `ObjectId`.** The driver only generates an `ObjectId` for a document that arrives without an `_id`, so supplying the minted key is the whole mechanism: `_id` written straight from the key, as the article says. `Standard` is explicit because the driver refuses to serialize a bare `Guid` without a representation, and it is the portable one.

**Both providers order `Log` by `Seq`, and so does `InMemoryEntityStore`.** `Seq` is the domain's ordering and always was; ordering by it is now possible on the EF side because the domain owns identity there too.

**`EntityStoreContractTests` gains a fact that appends records whose insertion order deliberately disagrees with their `Seq` order, asserts `Seq` order, and asserts the `PseudoKey` round-trips.** It was mutation-checked rather than assumed: the implementer stripped the `OrderBy` from the store and confirmed the new fact fails, then restored it. A contract test nobody has watched fail is a contract test nobody has verified.

**`SK0007` makes the rule a compile error.** Two shapes are decidable from symbols alone, and both are the ways this rule gets broken in practice:

1. An EF model configuration calling `ValueGeneratedOnAdd()`, `ValueGeneratedOnAddOrUpdate()`, `UseIdentityColumn()`, `UseSerialColumn()`, or `UseHiLo()`. These are the ways EF asks the database for a key. `ValueGeneratedNever()` is deliberately absent from the list: it is the fix, not the violation.
2. A member typed `MongoDB.Bson.ObjectId`, most pointedly one carrying `[BsonId]`. The document-store form of the same mistake, and the second offender the article names by name.

**False positives were designed against, because a rule people cannot act on gets suppressed — and `NotConfigurable` means they cannot suppress it, so the only remaining exit would be deleting the rule.** The EF shape is gated on the resolved symbol being declared under `Microsoft.EntityFrameworkCore`, not on the method name, so a first-party helper that happens to be called `UseHiLo` is untouched. The Mongo shape fires only on a declared property or field, never on a local, a parameter, or a return value, so code that merely reads an `ObjectId` out of someone else's document is not a violation of anything; `ObjectId?` is unwrapped so the obvious workaround does not work. The diagnostic's description states the fix rather than restating the rule: mint a `PseudoKey` in the domain, persist that value as the key, and tell each provider never to invent one — `ValueGeneratedNever()` on the EF side, a `[BsonId]` holding the minted `Guid` on the Mongo side.

**Analyzer coverage now extends to `engine/src`, through a new `engine/src/Directory.Build.props`.** This is a real change to a scoping decision ADR-0028 made deliberately, and it is made for a reason that did not exist then: `SK0007` is a rule about persistence adapters, and every persistence adapter in this repo lives in the engine. `StatechartDbContext` and the Mongo document types are its actual targets. A rule that cannot reach its own targets enforces nothing, which is the same objection ADR-0028 raised against shipping a cross-module rule with no second module to fire on.

ADR-0028's scoping argument is narrower than it first reads and survives intact. What it declined to impose on the engine was the *layer vocabulary* — `Domain`/`Application`/`Transport`/`Infrastructure` — on the grounds that the engine's folder shape encodes a different architectural idea. That reasoning is about `SK0004`'s subject matter, not about the engine being off-limits to analysis. `SK0004` remains inert in the engine for exactly the reason ADR-0028 gave: no engine namespace carries a layer segment, so the map matches nothing there. `SK0001`-`SK0003` remain inert too, gating as they do on `Shokunin.Modules.*` assembly names. Both were verified by building the engine with the analyzer attached rather than assumed; see "Enforced by".

**The `ProjectReference` is `ReferenceOutputAssembly="false"`, so this is not a runtime dependency.** It is the standard build-time analyzer attachment — the compiler loads `Shokunin.Analyzers.dll` into its own process during the build, and nothing in the engine's shipped output references it. The engine libraries' package graph is unchanged, which matters because those libraries are meant to be consumable outside this repo.

**`engine/src/Directory.Build.props` explicitly imports the repository-root `Directory.Build.props`, and supplies `ArchLayers.txt` as `AdditionalFiles`.** Both are load-bearing rather than ceremonial. MSBuild imports only the nearest `Directory.Build.props` walking up from a project and then stops, so without the explicit import every engine project would silently lose `TargetFramework`, `Nullable`, `ImplicitUsings`, `UseArtifactsOutput`, and `RunSettingsFilePath` — the same trap `service/src/Directory.Build.props` already documents in a comment, and the same mechanism copied to defuse it. And `SK0005` is a `CompilationEnd` diagnostic that fires when the ruleset cannot be found, so attaching the analyzer without `ArchLayers.txt` would fail every engine project's build.

**`SK0007` and `ADR-0030` were reserved by Slice 1's planning documents and are taken here.** Slice 1's definition catalog reserved `SK0007` for the cross-module analyzer rule and `ADR-0030` for the catalog's own decision record. This work landed on both numbers first, so `docs/superpowers/specs/2026-08-23-definition-catalog-design.md` now names `SK0008` and `ADR-0031`, ADR-0028's "next free id is `SK0007`" note is corrected, and `ROADMAP.md`'s Slice 1 bullet is updated. Numbering is first-come; the alternative is two rules with one id, which is worse than a renumbered spec.

## Consequences

Identity is one type across every provider, and it is the domain's type. Swapping the store no longer swaps the id type with it, which is the property the article names as the real cost of the default.

An entity has its id before the insert, so nothing has to wait for a round-trip to learn what it just created. Nothing in this repo depended on that ordering today; the point is that no future code can accidentally acquire the dependency, because there is no round-trip that yields identity to depend on.

The cost the article names applies here too and is accepted: "a Guid is wider than an `int` and not sequential, so it indexes and clusters worse on a hot write path." The transition log is an append-heavy table, so this is the shape where the cost is most real. It is not measured, and it is not claimed to be free — it is judged worth the store-independence, on the same reasoning the blueprint gives.

`MongoEntityStore`'s `SetIgnoreExtraElements(true)` static constructor is gone rather than carried forward. It existed only because `TransitionRecord` had no id member for the driver to bind `_id` to; giving the record real identity removed the reason for the workaround instead of leaving it in place beside the fix.

Every project under `engine/src` now pays analyzer load and analysis time on each build, and every engine project's build is now coupled to `ArchLayers.txt` existing. That coupling is the point of `SK0005`, not a side effect of it.

Adding a rule to `ArchLayers.txt` now affects the engine as well as the service. Nothing in the map matches an engine namespace today, but a future rule written with only `service/src` in mind would reach further than its author expects. The file's header comment already says changing it is a law change; its jurisdiction is now wider, and that is recorded here.

## Enforced by

`SK0007` (`StoreAssignedIdentity`, `tools/analyzers/Shokunin.Analyzers/DomainMintedIdentityAnalyzer.cs`) is a `NotConfigurable` build error, matching `SK0001`-`SK0006`, so `.editorconfig`, `NoWarn`, and `#pragma` cannot silence it.

`Sk0007Tests` (`tools/analyzers/Shokunin.Analyzers.Tests/Sk0007Tests.cs`) covers both shapes firing and, at least as importantly, the negative cases staying green: `ValueGeneratedOnAdd()` reports, `ValueGeneratedOnAddOrUpdate()` reports, the three provider extension methods each report, an `[BsonId] ObjectId` member reports, a plain `ObjectId` member reports, an `ObjectId?` member reports — while `ValueGeneratedNever()` does not, a first-party method named `UseHiLo` does not, a `[BsonId] Guid` member (the shape this ADR asks for) does not, and a local `ObjectId` does not.

**The deliberate-violation proof, run against real engine code rather than test stubs**, in the manner ADR-0028 established. Changing `StatechartDbContext`'s `b.Property(r => r.Id).ValueGeneratedNever()` to `ValueGeneratedOnAdd()` and running `dotnet build engine/src/Shokunin.Persistence.EntityFramework -maxcpucount:1` reported `error SK0007: 'ValueGeneratedOnAdd()' asks the database to generate the key`; reverting returned the build to zero errors. Adding a `public ObjectId Probe { get; set; }` member to `TransitionDocument` and running `dotnet build engine/src/Shokunin.Persistence.Mongo -maxcpucount:1` reported `error SK0007: 'Probe' is a persisted member typed 'MongoDB.Bson.ObjectId'`; reverting returned the build to zero errors. Both ran against the real EF Core and Mongo driver references, so the symbol gates are proven against the actual APIs and not only against the harness stubs.

**That the analyzer attachment did not disturb the engine was verified, not assumed.** `dotnet build Shokunin.sln -maxcpucount:1` completes with zero errors and no `SK0001`-`SK0006` diagnostic anywhere in `engine/src`, which is the evidence behind the inertness claims above.

The `Log` ordering divergence is guarded by the new fact in `EntityStoreContractTests` (`engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`), which appends records out of `Seq` order and asserts `Seq` order plus `PseudoKey` round-trip. It runs against every provider the suite covers. **Treat it the way CLAUDE.md treats the other behavior-asserting safety tests**: it is the only thing in the repo that distinguishes insertion order from domain order, and weakening it returns the codebase to a state where two providers can disagree about history and every test still passes.

## Open edges

**`PseudoKey` lives in `Shokunin.Statecharts`, and that is the wrong home for it.** It is a general identity primitive — nothing about it is statechart-specific — sitting inside a statechart assembly, next to `EntityInstance` and `TransitionRecord`, the only types that use it today.

The reason is structural, not an oversight. The natural home is a shared kernel, and `Shokunin.SharedKernel` is under `service/`; ADR-0001 forbids the engine from referencing the service, so the engine cannot reach it. `Shokunin.Persistence.Abstractions` is engine-side and reachable, and is the wrong answer for a different reason: identity originating in the persistence layer is the precise thing this ADR rejects, and putting the type there would encode the opposite of the decision in the dependency graph.

**This is right for one consumer and wrong for two.** With a single engine assembly minting keys, the type sits beside its only users and no other assembly is dragged into a statechart dependency to get an id. The moment a second engine assembly needs to mint one — or a module wants to hold a `PseudoKey` in a domain type — the placement forces the wrong reference, and the fix at that point is an engine-side shared-kernel assembly (`Shokunin.Kernel` or similar) holding the primitives every engine library may use, with `Shokunin.Statecharts` type-forwarding or simply re-referencing. **The trigger for making that move is the second minting assembly, not a tidiness pass.** Moving it earlier means creating an assembly with one type in it to satisfy a symmetry nothing is currently paying for.

**`EntityInstance` still identifies itself with a caller-supplied `string`, not a `PseudoKey`.** That is a deliberate non-change: an entity id is externally meaningful in this system — callers create entities under ids they choose and address them by those ids over HTTP — so it is a natural key, not a surrogate one, and this ADR is about surrogate identity the store would otherwise invent. Nothing about a caller-supplied string is store-assigned. It is recorded here because "one type has a `PseudoKey` and the other does not" reads as an incomplete migration otherwise, and it is not one.

**Wrapping those natural keys in `EntityId` / `DefinitionId` value types was scoped and rejected on 2026-08-23.** The proposal was type safety, not identity ownership — a `string` accepts anything, and nothing stops a definition id being passed where an entity id belongs. It was rejected because the protection is speculative and the cost is not. The only call site where both ids appear together is Slice 2's `POST /v1/entities`, which one test covers more cheaply than a type system, and no such mix-up has ever occurred. Against that: converters for four serialization stacks (Newtonsoft, `System.Text.Json`, EF, Mongo), 22 engine call sites, and one concentrated hazard — `StateEventInput` **is** the `TransitionWorkflow` instance's persisted `Data`, so a wrapper that serialized as `{"Value":"f1"}` rather than a bare string would leave every parked transition workflow unable to resume, failing on read rather than on write, with a green suite. `SK0007` earns its build-breaking cost because it catches a defect this repository actually shipped; a typed identifier would guard a defect nobody has written. Do not re-propose this without a real occurrence to point at.

**`SK0007` does not see every way a store could assign a key.** A raw SQL `DEFAULT nextval(...)`, a database trigger, an `IValueGenerator` registered through `HasValueGenerator`, or a Mongo document whose `_id` is simply omitted are all outside what the analyzer decides, because none of them is a fixed symbol the rule could match without either a per-name allow-list to rot or a false-positive rate that would get the rule deleted. The rule covers the shapes people actually reach for by default; it is a gate against the common path, not a proof of absence, and it should not be described as the latter.

**No rule enforces that a domain type minting identity does so at construction.** `PseudoKey.New()` called late — after a partially built object has been handed around — satisfies `SK0007` while giving up part of what the rule buys, since the id does not exist for the whole object's life. That is a design property an analyzer would have to guess at, and review is the only gate on it today.
