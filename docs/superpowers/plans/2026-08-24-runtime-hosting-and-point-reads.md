# Runtime hosting and point reads (Slice 2) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Host the statechart runtime in the Shokunin service for the first time, resolving each entity's pinned definition version from the catalog at runtime, and expose create/read/read-history over HTTP on both persistence providers.

**Architecture:** The engine gains a narrow read-only `IDefinitionTextResolver` port (`(id, version) -> text`) and a `StatechartCatalog` singleton that parses and compiles each version once and caches it forever — sound only because ADR-0031 made versions immutable. `StatechartDispatcher` and both transition steps stop taking an injected `StatechartDefinition` and instead resolve from the pin stored on the entity they already load. The service's composition root is extracted into a `HostComposition` type parameterized by provider, so the same wiring boots on Postgres or Mongo and the HTTP suite runs on both.

**Tech Stack:** .NET 10 (SDK pinned to 10.0.102 by `global.json`), workflow-core 3.14.0 unmodified, EF Core 8.0.17, MongoDB C# driver, FastEndpoints 8.2.0, xUnit + FluentAssertions, EphemeralMongo, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-08-24-runtime-hosting-and-point-reads-design.md` — read it before Task 1. The plan argues from it and does not restate its reasoning.

## Global Constraints

- Build and test with `dotnet test Shokunin.sln -maxcpucount:1`. The `-maxcpucount:1` is required, never optional, in every command including CI and anything a subagent scripts.
- Never fork workflow-core. Every customization goes through public extension points.
- US English in every identifier, comment, commit message, and document.
- Conventional Commits: `type(scope): subject`.
- Markdown is one line per paragraph. Never hard-wrap to a column width. The PostToolUse hook `.claude/hooks/check-hard-wraps.ts` fails the edit and names offending lines.
- Comments and identifiers stay sober. No character voice, no jokes, no tangents.
- TDD: the failing test comes first, then the minimal implementation, then the refactor.
- `main` is protection-locked. All work lands on branch `feat/slice-2-runtime-hosting` and merges by pull request.
- A context's EF migrations live in that context's own provider assembly. Adding or changing a mapped column means adding a migration, never editing `OnModelCreating` alone.
- Analyzer rules are build errors, not conventions: `SK0001` (endpoints derive from `ResultEndpoint`), `SK0003` (route is a versioned string literal), `SK0004`-`SK0006` (layer map), `SK0007` (no store-assigned identity), `SK0008` (a module reaches another only through its `.Contracts` assembly).
- `ArchLayers.txt` needs no edit for a new module. Its patterns are wildcarded on the layer segment (`*.Domain`), so `Shokunin.Modules.Entities.Domain` and `.Transport` are covered the moment they exist.

---

## File Structure

**Engine, created:**

- `engine/src/Shokunin.Statecharts/Definition/IDefinitionTextResolver.cs` — the narrow read-only port. One method.
- `engine/src/Shokunin.Statecharts/Definition/CompiledStatechart.cs` — the compiled bundle: definition plus its resolver plus its validator.
- `engine/src/Shokunin.Statecharts/Definition/StatechartCatalog.cs` — resolve, parse, compile, validate, cache.
- `engine/src/Shokunin.Persistence.Postgres/Migrations/` — one new migration adding the two pin columns.
- `engine/tests/Shokunin.Statecharts.Tests/StatechartCatalogTests.cs` — the catalog's own unit tests.

**Engine, modified:**

- `engine/src/Shokunin.Statecharts/Runtime/EntityInstance.cs` — gains `DefinitionId` and `DefinitionVersion`.
- `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs` — `Clone` carries the pin.
- `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs` — catalog instead of definition; `Create` gains the pin.
- `engine/src/Shokunin.Statecharts/Durable/IStatechartDispatcher.cs` — `Create` signature.
- `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs` — catalog instead of definition, resolver, and validator.
- `engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs` — catalog instead of definition.
- `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs` — `EntityRow` gains two columns.
- `engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs` — `ToRow`/`ToInstance` carry the pin; `Save`/`SaveWithLog` deliberately do not.
- `engine/src/Shokunin.Persistence.Mongo/EntityDocument.cs` — off `_id`, gains the pin.
- `engine/src/Shokunin.Persistence.Mongo/MongoEntityStore.cs` — filters move to `EntityId`.
- `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs` — the unique index.
- `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs` — two new facts.

**Service, created:**

- `service/src/Shokunin.Modules.Entities/Shokunin.Modules.Entities.csproj`
- `service/src/Shokunin.Modules.Entities/EntitiesModule.cs`
- `service/src/Shokunin.Modules.Entities/Domain/EntityId.cs` — the id guard, one place.
- `service/src/Shokunin.Modules.Entities/Domain/EntityCreator.cs` — resolve the definition, guard the id, create.
- `service/src/Shokunin.Modules.Entities/Domain/EntityReader.cs` — point reads with modeled not-found.
- `service/src/Shokunin.Modules.Entities/Transport/EntityContracts.cs` — wire shapes.
- `service/src/Shokunin.Modules.Entities/Transport/CreateEntityEndpoint.cs`
- `service/src/Shokunin.Modules.Entities/Transport/GetEntityEndpoint.cs`
- `service/src/Shokunin.Modules.Entities/Transport/GetEntityTransitionsEndpoint.cs`
- `service/src/Shokunin.Modules.Definitions/CatalogDefinitionTextResolver.cs` — the engine port, implemented internally over `IDefinitionStore`.
- `service/src/Shokunin.Host/HostComposition.cs` — the provider-parameterized composition root.
- `service/tests/Shokunin.IntegrationTests/MongoAppFactory.cs`
- `service/tests/Shokunin.IntegrationTests/EntityEndpointTests.cs` — abstract suite plus two provider subclasses.
- `service/tests/Shokunin.IntegrationTests/StatechartWalkTests.cs` — end-to-end plus pinning, both providers.

**Service, modified:**

- `service/src/Shokunin.Host/Program.cs` — shrinks to configuration plus one `HostComposition` call.
- `service/src/Shokunin.Host/Shokunin.Host.csproj` — references both providers and the new module.
- `service/src/Shokunin.Modules.Definitions.Contracts/IDefinitionCatalog.cs` — gains `Read`.
- `service/src/Shokunin.Modules.Definitions/DefinitionCatalogAdapter.cs` — implements `Read`.
- `service/src/Shokunin.Modules.Definitions/DefinitionsModule.cs` — registers the text resolver.
- `service/tests/Shokunin.IntegrationTests/OneStoreInvariantTests.cs` — reworded to the deployed default.
- `docs/adr/0032-statechart-runtime-hosting.md`, `ROADMAP.md`, `CLAUDE.md`, `NOTES.md`.

---

## Task 1: The definition pin on `EntityInstance`, across all three stores

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Runtime/EntityInstance.cs`
- Modify: `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs:63-67`
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs:30-41,63-71`
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/EntityDocument.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoEntityStore.cs`
- Create: one migration under `engine/src/Shokunin.Persistence.Postgres/Migrations/`
- Test: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`

**Interfaces:**
- Produces: `EntityInstance.DefinitionId` (`string`, `required`, `init`) and `EntityInstance.DefinitionVersion` (`int`, `required`, `init`). Every later task constructs `EntityInstance` with both.

**Context the implementer needs:** `EntityInstance.Id` and `EntityInstance.EntityType` are already `required ... { get; init; }`, so the two new members follow the established shape. Making them `required` breaks all **30** `new EntityInstance { ... }` construction sites in the repository. That is the intended behavior: a construction site that does not state the pin is a site that has not thought about it, and the compiler naming each one is cheaper than discovering an unpinned entity at runtime.

- [ ] **Step 1: Write the failing contract fact**

Add to `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`:

```csharp
    [Fact]
    public void Create_then_load_round_trips_the_definition_pin()
    {
        var s = NewStore();
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 3,
            State = "plan",
            Status = EntityStatus.WaitingOnHuman,
            Data = new JObject(),
            Seq = 0
        });

        var e = s.Load("e1")!;
        e.DefinitionId.Should().Be("feature-statechart");
        e.DefinitionVersion.Should().Be(3);
    }

    [Fact]
    public void Save_does_not_change_the_definition_pin()
    {
        var s = NewStore();
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 1,
            State = "plan",
            Data = new JObject(),
            Seq = 0
        });

        var e = s.Load("e1")!;
        e.State = "build";
        s.Save(e);

        var reloaded = s.Load("e1")!;
        reloaded.State.Should().Be("build");
        reloaded.DefinitionId.Should().Be("feature-statechart");
        reloaded.DefinitionVersion.Should().Be(1);
    }
```

- [ ] **Step 2: Run the tests and confirm they fail to compile**

- Run: `dotnet build engine/tests/Shokunin.Persistence.Contract.Tests -maxcpucount:1`
- Expected: compile errors — `EntityInstance` has no `DefinitionId` or `DefinitionVersion`.

- [ ] **Step 3: Add the two members to `EntityInstance`**

```csharp
public sealed class EntityInstance
{
    public required string Id { get; init; }
    public required string EntityType { get; init; }

    /// <summary>The catalog definition id this entity was created against. Set once at creation and
    /// never rewritten: an entity keeps running the definition text it started on for its whole life,
    /// regardless of a later publish against the same id (ADR-0031).</summary>
    public required string DefinitionId { get; init; }

    /// <summary>The CATALOG-assigned version of <see cref="DefinitionId"/> this entity is pinned to.
    /// Distinct from the statechart document's own internal "version" field, which the catalog does
    /// not read and which this member never holds.</summary>
    public required int DefinitionVersion { get; init; }

    public required string State { get; set; }
    public EntityStatus Status { get; set; }
    public JObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}
```

- [ ] **Step 4: Carry the pin through `InMemoryEntityStore.Clone`**

```csharp
    private static EntityInstance Clone(EntityInstance e) => new()
    {
        Id = e.Id, EntityType = e.EntityType,
        DefinitionId = e.DefinitionId, DefinitionVersion = e.DefinitionVersion,
        State = e.State, Status = e.Status,
        Data = (Newtonsoft.Json.Linq.JObject)e.Data.DeepClone(), Seq = e.Seq, ClosedAt = e.ClosedAt
    };
```

- [ ] **Step 5: Add the two columns to `EntityRow` and map them**

In `StatechartDbContext.cs`, add to `EntityRow`:

```csharp
    public string DefinitionId { get; set; } = string.Empty;
    public int DefinitionVersion { get; set; }
```

and inside the `modelBuilder.Entity<EntityRow>` block, after the `EntityType` line:

```csharp
            b.Property(e => e.DefinitionId).HasMaxLength(200).IsRequired();
            b.Property(e => e.DefinitionVersion).IsRequired();
```

- [ ] **Step 6: Carry the pin through `EfEntityStore`'s translation, and NOT through its writes**

In `ToRow`, add `DefinitionId = entity.DefinitionId, DefinitionVersion = entity.DefinitionVersion,`. In `ToInstance`, add `DefinitionId = row.DefinitionId, DefinitionVersion = row.DefinitionVersion,`.

Do **not** add `SetProperty` calls for either column in `Save` or `SaveWithLog`. Add this comment above the `ExecuteUpdate` in each:

```csharp
        // DefinitionId/DefinitionVersion are deliberately absent from this update. The pin is written
        // once by Create and a transition must never rewrite it -- a pin a transition could change is
        // not a pin (ADR-0031, slice 2).
```

- [ ] **Step 7: Add the two elements to `EntityDocument` and carry them through `MongoEntityStore`**

In `EntityDocument.cs`, after the `EntityType` member:

```csharp
    [BsonElement("definitionId")]
    public string DefinitionId { get; set; } = string.Empty;

    [BsonElement("definitionVersion")]
    public int DefinitionVersion { get; set; }
```

Add the same two assignments to `ToDocument` and `ToInstance` in `MongoEntityStore`. Confirm by reading that `Save`/`SaveWithLog` build their update from an explicit `Builders<EntityDocument>.Update` set or a full replace: if they use a full document replace, the pin travels with it correctly because `ToDocument` receives the loaded entity; if they use an explicit update set, do not add the pin to it, for the same reason as Step 6.

- [ ] **Step 8: Fix every construction site the compiler names**

- Run: `dotnet build Shokunin.sln -maxcpucount:1`

Work through each error. There are roughly 30 `new EntityInstance` sites across the engine test suites. For a test that does not care about the pin, use `DefinitionId = "test-def", DefinitionVersion = 1`. Do not introduce a helper factory that hides the pin — the point of `required` is that each site states it.

- [ ] **Step 9: Add the EF migration**

- Run: `dotnet ef migrations add AddEntityDefinitionPin --project engine/src/Shokunin.Persistence.Postgres --maxcpucount:1`

If it fails with `error MSB4057: The target "GetEFProjectMetadata" does not exist in the project`, re-run with `--msbuildprojectextensionspath artifacts/obj/Shokunin.Persistence.Postgres`. This project has generated migrations before, so it should not need the flag.

Read the generated migration and confirm it is two `AddColumn` calls against `entities` with `nullable: false` and defaults of `""` and `0`. No table is dropped and no primary key changes.

- [ ] **Step 10: Run the contract tests on all three providers**

- Run: `dotnet test engine/tests/Shokunin.Persistence.Contract.Tests engine/tests/Shokunin.Persistence.Mongo.Tests engine/tests/Shokunin.Persistence.Postgres.Tests engine/tests/Shokunin.Statecharts.Tests -maxcpucount:1`
- Expected: PASS, including `StatechartModelDriftTests`, which is what catches a mapped column with no migration.

- [ ] **Step 11: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 12: Commit**

```bash
git add -A
git commit -m "feat(statecharts): pin the definition id and version on EntityInstance"
```

---

## Task 2: `EntityDocument` moves off Mongo's `_id`

**Files:**
- Modify: `engine/src/Shokunin.Persistence.Mongo/EntityDocument.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoEntityStore.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs`
- Test: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`

**Interfaces:**
- Consumes: `EntityInstance.DefinitionId`/`DefinitionVersion` from Task 1.
- Produces: no API change. `EntityDocument.EntityId` replaces `EntityDocument.Id` as the entity-id member.

**Context the implementer needs:** the MongoDB C# driver's `IdMemberConvention` maps any member named `Id`, `id`, or `_id` to `_id` automatically — the `[BsonId]` attribute is not what causes it. Renaming the member is therefore the actual fix, not removing the attribute. With no mapped id member the server still assigns an `_id`, and on read the driver throws on an element matching no property unless the class carries `[BsonIgnoreExtraElements]`.

Duplicate detection changes character here. `MongoEntityStore.Create` catches `MongoWriteException` with `ServerErrorCategory.DuplicateKey`, and until now `_id`'s implicit uniqueness is what that catch fired on. After this change the catch fires only if an explicit unique index exists on `entityId`. Without it, a duplicate create silently succeeds on Mongo while returning `409` on Postgres.

- [ ] **Step 1: Write the failing duplicate-create fact**

Add to `EntityStoreContractTests.cs`:

```csharp
    [Fact]
    public void Create_rejects_a_duplicate_id()
    {
        var s = NewStore();
        var first = new EntityInstance
        {
            Id = "dup",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 1,
            State = "plan",
            Data = new JObject(),
            Seq = 0
        };
        s.Create(first);

        var second = new EntityInstance
        {
            Id = "dup",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 1,
            State = "plan",
            Data = new JObject(),
            Seq = 0
        };

        var act = () => s.Create(second);
        act.Should().Throw<ConcurrencyException>();
    }
```

- [ ] **Step 2: Run it and confirm it passes on all three providers today**

- Run: `dotnet test engine/tests/Shokunin.Persistence.Contract.Tests engine/tests/Shokunin.Persistence.Mongo.Tests engine/tests/Shokunin.Persistence.Postgres.Tests engine/tests/Shokunin.Statecharts.Tests --filter FullyQualifiedName~Create_rejects_a_duplicate_id -maxcpucount:1`
- Expected: PASS everywhere. This is the baseline. On Mongo it currently passes because of `_id`'s implicit uniqueness — which the next steps remove, so this fact is what must keep it honest.

- [ ] **Step 3: Move `EntityDocument` off `_id`**

```csharp
/// <remarks>
/// This type deliberately declares NO member named Id. The MongoDB C# driver's IdMemberConvention
/// maps any member named Id/id/_id onto _id regardless of whether [BsonId] is present, so the
/// rename -- not the removal of an attribute -- is what keeps the caller's domain-meaningful entity
/// id out of _id. The server assigns its own ObjectId for _id, which nothing here reads;
/// [BsonIgnoreExtraElements] is what stops that unmapped element from throwing on deserialization,
/// and is load-bearing rather than tidiness. Uniqueness of entityId is therefore NOT implicit any
/// more: MongoStatechartSchemaInitializer creates the unique index that MongoEntityStore.Create's
/// duplicate-key catch depends on.
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class EntityDocument
{
    [BsonElement("entityId")]
    public string EntityId { get; set; } = string.Empty;

    // ... the remaining members unchanged, including the Task 1 pin elements
}
```

- [ ] **Step 4: Point `MongoEntityStore`'s filters at `EntityId`**

Every `Builders<EntityDocument>.Filter.Eq(e => e.Id, ...)` becomes `Filter.Eq(e => e.EntityId, ...)`, including inside `SeqFence`. `ToDocument` sets `EntityId = entity.Id`; `ToInstance` reads `Id = document.EntityId`.

- [ ] **Step 5: Create the unique index**

```csharp
public sealed class MongoStatechartSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public async Task Initialize(CancellationToken ct)
    {
        await database.GetCollection<TransitionDocument>("transition_log").Indexes.CreateOneAsync(
            new CreateIndexModel<TransitionDocument>(
                Builders<TransitionDocument>.IndexKeys.Ascending(r => r.EntityId).Ascending(r => r.Seq),
                new CreateIndexOptions { Name = "ix_transition_log_entity_seq" }),
            cancellationToken: ct);

        // Load-bearing, not an optimization. EntityDocument no longer stores the entity id in _id, so
        // this index IS the uniqueness arbiter that MongoEntityStore.Create's DuplicateKey catch fires
        // on. Without it a duplicate create silently succeeds on Mongo while Postgres returns 409 --
        // a divergence in behavior, not merely in error mapping. EntityStoreContractTests'
        // Create_rejects_a_duplicate_id is the fact that proves it, and it was mutation-checked.
        await database.GetCollection<EntityDocument>("entities").Indexes.CreateOneAsync(
            new CreateIndexModel<EntityDocument>(
                Builders<EntityDocument>.IndexKeys.Ascending(e => e.EntityId),
                new CreateIndexOptions { Name = "ux_entities_entity_id", Unique = true }),
            cancellationToken: ct);
    }
}
```

- [ ] **Step 6: Confirm the Mongo contract subclass runs the schema initializer**

Read `engine/tests/Shokunin.Persistence.Mongo.Tests/MongoEntityStoreTests.cs`. Its `NewStore()` must call `new MongoStatechartSchemaInitializer(db).Initialize(CancellationToken.None).GetAwaiter().GetResult()` before returning the store, exactly as `MongoDefinitionStoreTests.NewStore()` already does — because the unique index IS the arbiter, and without it the duplicate fact would pass by accident on an unconstrained collection. Add the call if it is absent.

- [ ] **Step 7: Run the tests**

- Run: `dotnet test engine/tests/Shokunin.Persistence.Mongo.Tests -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 8: Mutation-check the duplicate fact**

This step is mandatory and must not be skipped. Temporarily comment out the `entities` index creation added in Step 5.

- Run: `dotnet test engine/tests/Shokunin.Persistence.Mongo.Tests --filter FullyQualifiedName~Create_rejects_a_duplicate_id -maxcpucount:1`
- Expected: **FAIL**. If it passes, the fact is not proving what it claims — stop and diagnose before restoring anything.

Restore the index creation, re-run, and confirm PASS. Record both observed outcomes in the commit message body.

- [ ] **Step 9: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 10: Commit**

```bash
git add -A
git commit -m "fix(persistence): keep the domain entity id out of Mongo's _id

The driver's IdMemberConvention maps any member named Id onto _id whether or
not [BsonId] is present, so EntityDocument.Id is renamed to EntityId and the
class gains [BsonIgnoreExtraElements] for the server-assigned _id it no longer
maps. Uniqueness is no longer implicit, so MongoStatechartSchemaInitializer now
creates a unique index on entityId -- the arbiter MongoEntityStore.Create's
duplicate-key catch depends on.

Mutation-checked: with the new index commented out,
Create_rejects_a_duplicate_id fails on Mongo; with it restored, it passes."
```

---

## Task 3: `StatechartCatalog` — resolve, compile, cache

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Definition/IDefinitionTextResolver.cs`
- Create: `engine/src/Shokunin.Statecharts/Definition/CompiledStatechart.cs`
- Create: `engine/src/Shokunin.Statecharts/Definition/StatechartCatalog.cs`
- Test: `engine/tests/Shokunin.Statecharts.Tests/StatechartCatalogTests.cs`

**Interfaces:**
- Consumes: `StatechartLoader.Load(string json) -> StatechartDefinition`, `TransitionResolver(IPathBinder binder)`, `DataSchemaValidator(JObject? dataSchema)`.
- Produces:
  - `IDefinitionTextResolver.Resolve(string definitionId, int version, CancellationToken ct) -> Task<string?>`
  - `CompiledStatechart(StatechartDefinition Definition, TransitionResolver Resolver, DataSchemaValidator Validator)`
  - `StatechartCatalog.Get(string definitionId, int version, CancellationToken ct) -> Task<CompiledStatechart>`
  - `StatechartCatalog.Get(EntityInstance entity, CancellationToken ct) -> Task<CompiledStatechart>`, an overload reading the pin off the entity. Tasks 4 and 10 call both.

**Context the implementer needs:** `StatechartDispatcher`'s constructor currently throws `NotSupportedException` when a non-terminal initial state declares an activity, because the durable `Create` path writes the entity and returns without launching it — leaving the entity `InProgress` with nothing running. That check moves here. It must NOT move into `StatechartLoader`: the in-memory `StatechartRuntime.Create` does launch an initial activity, so the shape is legitimate there and rejecting it at load would remove a real capability.

- [ ] **Step 1: Write the failing tests**

Create `engine/tests/Shokunin.Statecharts.Tests/StatechartCatalogTests.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartCatalogTests
{
    private const string Valid = """
    {
      "entityType": "feature",
      "version": 1,
      "initial": "plan",
      "states": {
        "plan": { "on": { "go": [ { "to": "done" } ] } },
        "done": { "terminal": true }
      }
    }
    """;

    private const string InitialActivity = """
    {
      "entityType": "feature",
      "version": 1,
      "initial": "plan",
      "states": {
        "plan": { "activity": "plan-wf", "on": { "go": [ { "to": "done" } ] } },
        "done": { "terminal": true }
      }
    }
    """;

    private sealed class StubResolver(string? text) : IDefinitionTextResolver
    {
        public int Calls { get; private set; }

        public Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(text);
        }
    }

    private static StatechartCatalog NewCatalog(IDefinitionTextResolver resolver) =>
        new(resolver, new StatechartLoader(), new JsonPathBinder());

    [Fact]
    public async Task Get_compiles_the_definition_its_resolver_returns()
    {
        var catalog = NewCatalog(new StubResolver(Valid));

        var compiled = await catalog.Get("feature-statechart", 1, CancellationToken.None);

        compiled.Definition.EntityType.Should().Be("feature");
        compiled.Definition.Initial.Should().Be("plan");
        compiled.Resolver.Should().NotBeNull();
        compiled.Validator.Should().NotBeNull();
    }

    [Fact]
    public async Task Get_resolves_each_version_exactly_once()
    {
        var resolver = new StubResolver(Valid);
        var catalog = NewCatalog(resolver);

        await catalog.Get("feature-statechart", 1, CancellationToken.None);
        await catalog.Get("feature-statechart", 1, CancellationToken.None);

        resolver.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Get_throws_when_the_version_does_not_resolve()
    {
        var catalog = NewCatalog(new StubResolver(null));

        var act = async () => await catalog.Get("missing", 7, CancellationToken.None);

        (await act.Should().ThrowAsync<StatechartLoadException>())
            .Which.Message.Should().Contain("missing").And.Contain("7");
    }

    [Fact]
    public async Task Get_rejects_a_definition_whose_initial_state_declares_an_activity()
    {
        var catalog = NewCatalog(new StubResolver(InitialActivity));

        var act = async () => await catalog.Get("feature-statechart", 1, CancellationToken.None);

        (await act.Should().ThrowAsync<StatechartLoadException>())
            .Which.Message.Should().Contain("plan-wf");
    }
}
```

Note: replace `JsonPathBinder` with whatever concrete `IPathBinder` the engine already registers — read `engine/src/Shokunin.Workflows/Binding/` and use the same type `StatechartRuntime`'s existing tests use.

- [ ] **Step 2: Run and confirm the tests fail**

- Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests --filter FullyQualifiedName~StatechartCatalogTests -maxcpucount:1`
- Expected: FAIL — `StatechartCatalog`, `IDefinitionTextResolver`, and `CompiledStatechart` do not exist.

- [ ] **Step 3: Write `IDefinitionTextResolver`**

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// The engine's entire view of a definition store: one exact version's raw text, or null when that
/// version does not exist. Deliberately read-only and deliberately text -- publishing, listing,
/// deprecation, and version arbitration are a host concern (ADR-0001, ADR-0031), and the engine
/// stays unaware that a catalog exists at all.
/// </summary>
public interface IDefinitionTextResolver
{
    Task<string?> Resolve(string definitionId, int version, CancellationToken ct);
}
```

- [ ] **Step 4: Write `CompiledStatechart`**

```csharp
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// One definition version, parsed and compiled once. The resolver and validator are derived from the
/// definition and are meaningless apart from it, so they travel together rather than being resolved
/// separately by every consumer.
/// </summary>
public sealed record CompiledStatechart(
    StatechartDefinition Definition,
    TransitionResolver Resolver,
    DataSchemaValidator Validator);
```

- [ ] **Step 5: Write `StatechartCatalog`**

```csharp
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Definition;

/// <summary>
/// Resolves a pinned definition version to a compiled, reusable <see cref="CompiledStatechart"/>.
/// </summary>
/// <remarks>
/// <para>
/// The cache is unbounded and never invalidated. That is sound for exactly one reason: ADR-0031 made
/// stored definition versions immutable, so a given (id, version) can never denote different text
/// than it did on first resolution. If that invariant is ever relaxed, this cache becomes a
/// correctness bug rather than an optimization -- the entry point to fix is here, not at the callers.
/// </para>
/// <para>
/// The initial-activity rejection below moved here from StatechartDispatcher's constructor. The
/// durable Create path writes the entity and returns WITHOUT launching an initial state's activity,
/// so such an entity would sit InProgress forever with no running work. Checking at compile time
/// rather than at host boot means one bad definition fails only the entities that use it. It stays
/// out of StatechartLoader on purpose: the in-memory StatechartRuntime.Create DOES launch an initial
/// activity, so the shape is legitimate there and rejecting it at load would remove a real capability.
/// </para>
/// </remarks>
public sealed class StatechartCatalog(
    IDefinitionTextResolver resolver, StatechartLoader loader, IPathBinder binder)
{
    private readonly ConcurrentDictionary<(string Id, int Version), CompiledStatechart> _cache = new();

    public Task<CompiledStatechart> Get(EntityInstance entity, CancellationToken ct) =>
        Get(entity.DefinitionId, entity.DefinitionVersion, ct);

    public async Task<CompiledStatechart> Get(string definitionId, int version, CancellationToken ct)
    {
        if (_cache.TryGetValue((definitionId, version), out var cached)) return cached;

        var text = await resolver.Resolve(definitionId, version, ct).ConfigureAwait(false);
        if (text is null)
        {
            throw new StatechartLoadException(
                $"Definition '{definitionId}' version {version} could not be resolved.");
        }

        var compiled = Compile(definitionId, version, text);

        // GetOrAdd rather than an assignment: two callers racing the same cold key both compile, and
        // the loser's instance is discarded. Compilation is pure, so a discarded duplicate is waste,
        // never a correctness problem -- and holding a lock across the resolver's I/O would be worse.
        return _cache.GetOrAdd((definitionId, version), compiled);
    }

    private CompiledStatechart Compile(string definitionId, int version, string text)
    {
        var definition = loader.Load(text);

        if (string.IsNullOrWhiteSpace(definition.EntityType))
        {
            throw new StatechartLoadException(
                $"Definition '{definitionId}' version {version} declares no entityType.");
        }

        var initial = definition.States[definition.Initial];
        if (!initial.Terminal && initial.Activity is not null)
        {
            throw new StatechartLoadException(
                $"Definition '{definitionId}' version {version} cannot be hosted durably: initial " +
                $"state '{definition.Initial}' declares activity '{initial.Activity}'. The durable " +
                "Create path does not launch an initial state's activity, so such an entity would sit " +
                "InProgress with no running work. Model the kickoff as a transition out of an " +
                "activity-less initial state.");
        }

        return new CompiledStatechart(
            definition, new TransitionResolver(binder), new DataSchemaValidator(definition.DataSchema));
    }
}
```

- [ ] **Step 6: Run the tests**

- Run: `dotnet test engine/tests/Shokunin.Statecharts.Tests --filter FullyQualifiedName~StatechartCatalogTests -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 7: Commit**

```bash
git add -A
git commit -m "feat(statecharts): add StatechartCatalog over a narrow definition text port"
```

---

## Task 4: Rewire the dispatcher and both steps onto the catalog

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Durable/IStatechartDispatcher.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/ApplyTransitionStep.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/EnterStateStep.cs`
- Test: every file under `engine/tests/Shokunin.Statecharts.Durable.Tests/` that registers these types

**Interfaces:**
- Consumes: `StatechartCatalog.Get(EntityInstance, CancellationToken)` and `StatechartCatalog.Get(string, int, CancellationToken)` from Task 3.
- Produces: `IStatechartDispatcher.Create(string id, string definitionId, int definitionVersion, JObject data) -> Task<string>`. Task 8's `EntityCreator` calls exactly this.

**Context the implementer needs:** roughly 20 files in `Shokunin.Statecharts.Durable.Tests` register `StatechartDispatcher`, `ApplyTransitionStep`, and `EnterStateStep` with an `AddSingleton<StatechartDefinition>(...)` line. Each becomes a `StatechartCatalog` registration over a test `IDefinitionTextResolver` returning that test's fixture text. Write one shared test helper for this rather than 20 copies — but keep the per-test fixture selection explicit.

The dispatcher's per-call flow changes shape: it must resolve the compiled definition before it can compute the lock key, because the lock key is `$"{entityType}:{entityId}"` and `entityType` came from the injected definition. For `Dispatch`, load the entity first (through a scope), take `EntityType` off the entity itself — it is already stored there — and keep the lock key derivation unchanged in meaning. This is strictly better than resolving the definition to learn a value the entity already carries.

- [ ] **Step 1: Write the failing test**

Add to `engine/tests/Shokunin.Statecharts.Durable.Tests/` a new file `MultiDefinitionDispatchTests.cs` proving the thing that was impossible before: two entities on two different definitions, in one host, each transitioning by its own rules.

Copy the harness shape from `DispatcherEpochTests.cs:50-73` (`BuildHost`) and `:76-120` (schema init, seed, register, start), which is the smallest complete example in the project. The three lines that change are the definition registrations:

```csharp
private const string ChartA = """
{
  "entityType": "alpha",
  "version": 1,
  "initial": "start",
  "states": {
    "start": { "on": { "go": [ { "to": "x" } ] } },
    "x": { "terminal": true }
  }
}
""";

private const string ChartB = """
{
  "entityType": "beta",
  "version": 1,
  "initial": "start",
  "states": {
    "start": { "on": { "go": [ { "to": "y" } ] } },
    "y": { "terminal": true }
  }
}
""";

private sealed class TwoChartResolver : IDefinitionTextResolver
{
    public Task<string?> Resolve(string definitionId, int version, CancellationToken ct) =>
        Task.FromResult<string?>(definitionId switch
        {
            "chart-a" => ChartA,
            "chart-b" => ChartB,
            _ => null,
        });
}

private sealed class NoopActivityLauncher : IActivityLauncher
{
    public Task Launch(string activityId, EntityInstance entity) => Task.CompletedTask;
}

private static ServiceProvider BuildHost(string connectionString)
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

    var binder = new BinderRegistry().Resolve("jmespath");
    services.AddSingleton(binder);
    services.AddSingleton<StatechartLoader>();
    services.AddSingleton<IDefinitionTextResolver, TwoChartResolver>();
    services.AddSingleton(sp => new StatechartCatalog(
        sp.GetRequiredService<IDefinitionTextResolver>(),
        sp.GetRequiredService<StatechartLoader>(),
        binder));

    services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);
    services.AddSingleton<IActivityLauncher, NoopActivityLauncher>();
    services.AddSingleton<IEntityLock, InMemoryEntityLock>();
    services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

    // Every hand-built, DI-dependent step type TransitionWorkflow references MUST be registered
    // explicitly, or workflow-core silently stalls the instance.
    services.AddTransient<ApplyTransitionStep>();
    services.AddTransient<EnterStateStep>();

    return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
}

[Fact]
public async Task Two_entities_on_different_definitions_each_transition_by_their_own_definition()
{
    var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);
    using var provider = BuildHost(connectionString);

    using (var schemaScope = provider.CreateScope())
    {
        var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);
    }

    var host = provider.GetRequiredService<IWorkflowHost>();
    var registry = provider.GetRequiredService<IWorkflowRegistry>();
    var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();

    registry.RegisterWorkflow(TransitionWorkflow.Build());
    host.Start();
    try
    {
        await dispatcher.Create("a1", "chart-a", 1, new JObject());
        await dispatcher.Create("b1", "chart-b", 1, new JObject());

        // The SAME event type, routed differently by each entity's own pinned definition.
        await dispatcher.Dispatch("a1", new StateEvent("go"));
        await dispatcher.Dispatch("b1", new StateEvent("go"));

        using var checkScope = provider.CreateScope();
        var store = checkScope.ServiceProvider.GetRequiredService<IEntityStore>();
        store.Load("a1")!.State.Should().Be("x");
        store.Load("a1")!.EntityType.Should().Be("alpha");
        store.Load("b1")!.State.Should().Be("y");
        store.Load("b1")!.EntityType.Should().Be("beta");
    }
    finally
    {
        host.Stop();
    }
}
```

Read `StateEvent`'s constructor and `DispatcherEpochTests`' `_fixture` field before writing this, and match both. If `host.Stop()` throws during teardown, that is workflow-core 3.14.0 stopping its lifecycle publisher twice — see `WorkflowsInitializer.StopAsync`'s comment; copy whatever this project's other durable tests already do about it rather than inventing a new guard.

- [ ] **Step 2: Run it and confirm it fails**

- Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests --filter FullyQualifiedName~MultiDefinitionDispatchTests -maxcpucount:1`
- Expected: FAIL to compile — `StatechartDispatcher` takes a `StatechartDefinition`, and `Create` takes no pin.

- [ ] **Step 3: Change the `IStatechartDispatcher.Create` signature**

```csharp
    /// <summary>
    /// Seeds a new entity at the resolved definition's initial state and returns its id. The entity is
    /// PINNED to <paramref name="definitionId"/> and <paramref name="definitionVersion"/> for its whole
    /// life: every later transition resolves that exact version, never a later publish against the same
    /// id (ADR-0031).
    /// </summary>
    Task<string> Create(string id, string definitionId, int definitionVersion, JObject data);
```

- [ ] **Step 4: Rewire `StatechartDispatcher`**

Replace the `StatechartDefinition def` constructor parameter and the `_validator` field with `StatechartCatalog catalog`. Delete the constructor's `NotSupportedException` block entirely — it now lives in `StatechartCatalog.Compile` (Task 3), and leaving a duplicate here would fail at host boot again, which is the behavior this slice removes.

`Create` becomes:

```csharp
    public async Task<string> Create(string id, string definitionId, int definitionVersion, JObject data)
    {
        var compiled = await _catalog.Get(definitionId, definitionVersion, CancellationToken.None)
            .ConfigureAwait(false);
        compiled.Validator.Validate(data);

        var def = compiled.Definition;
        var state = def.States[def.Initial];
        var status = state.Terminal ? EntityStatus.Completed
                   : state.Activity is null ? EntityStatus.WaitingOnHuman
                   : EntityStatus.InProgress;

        var entity = new EntityInstance
        {
            Id = id,
            EntityType = def.EntityType,
            DefinitionId = definitionId,
            DefinitionVersion = definitionVersion,
            State = def.Initial,
            Status = status,
            Data = data,
            Seq = 0,
        };
        if (state.Terminal) entity.ClosedAt = _clock();

        using (var scope = _scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            store.Create(entity);   // the SINGLE creating write
        }

        return id;
    }
```

In `Dispatch`, the entity type for the span tag and the lock key must come from the entity rather than an injected definition. Load the entity through a scope at the top of the method, before the lock, and use `entity.EntityType`. If the entity does not exist, throw `InvalidOperationException($"Entity '{entityId}' not found.")` — the same message `ApplyTransitionStep` already uses. Keep the epoch gate exactly where it is, inside the lock; its own load stays.

- [ ] **Step 5: Rewire `ApplyTransitionStep`**

Replace the `StatechartDefinition def`, `TransitionResolver resolver`, and `DataSchemaValidator validator` constructor parameters with a single `StatechartCatalog catalog`. After loading the entity, resolve once:

```csharp
        var compiled = await _catalog.Get(entity, ctx.CancellationToken).ConfigureAwait(false);
        var def = compiled.Definition;
        var state = def.States[entity.State];
```

and use `compiled.Resolver` and `compiled.Validator` in place of the injected fields. Everything else in the method — the merge, the unhandled-event branch, the activity-failure branch, the `SaveWithLog`, the `PostWriteSeq` hand-off, the escalation cancellation — is unchanged.

- [ ] **Step 6: Rewire `EnterStateStep`**

Replace the `StatechartDefinition def` parameter with `StatechartCatalog catalog`; after loading the entity, `var def = (await _catalog.Get(entity, ctx.CancellationToken).ConfigureAwait(false)).Definition;` and continue unchanged.

- [ ] **Step 7: Update every test registration**

- Run: `dotnet build Shokunin.sln -maxcpucount:1` and work through each error. Each `services.AddSingleton(definition)` (or equivalent) becomes a `StatechartCatalog` registration over a stub resolver returning that test's fixture text, plus the pinned `Create` call.

Add one shared helper in the durable test project so this is written once:

```csharp
internal static class TestCatalog
{
    public const string DefinitionId = "test-chart";
    public const int Version = 1;

    public static StatechartCatalog Over(string json) =>
        new(new FixedTextResolver(json), new StatechartLoader(), new JsonPathBinder());

    private sealed class FixedTextResolver(string json) : IDefinitionTextResolver
    {
        public Task<string?> Resolve(string definitionId, int version, CancellationToken ct) =>
            Task.FromResult<string?>(json);
    }
}
```

- [ ] **Step 8: Run the durable suite**

- Run: `dotnet test engine/tests/Shokunin.Statecharts.Durable.Tests -maxcpucount:1`
- Expected: PASS, including the new `MultiDefinitionDispatchTests`.

If a completion wait times out, read `TestTimeouts.cs` and classify the wait before touching any number: a completion wait scales, a window asserting something did NOT happen must not, and a domain timing the scenario measures must never scale.

- [ ] **Step 9: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 10: Commit**

```bash
git add -A
git commit -m "feat(statecharts): resolve each entity's pinned definition at dispatch time

The dispatcher and both transition steps take StatechartCatalog instead of an
injected StatechartDefinition, resolving from the pin on the entity they already
load. One host can now run more than one statechart, which
MultiDefinitionDispatchTests proves. The initial-activity fail-fast moved from
the dispatcher's constructor to the catalog's compile step, so a bad definition
fails only the entities that use it rather than the host's boot."
```

---

## Task 5: Extract `HostComposition` and make the provider a parameter

**Files:**
- Create: `service/src/Shokunin.Host/HostComposition.cs`
- Modify: `service/src/Shokunin.Host/Program.cs`
- Modify: `service/src/Shokunin.Host/Shokunin.Host.csproj`
- Test: `service/tests/Shokunin.IntegrationTests/OneStoreInvariantTests.cs`

**Interfaces:**
- Produces:
  - `enum PersistenceProvider { Postgres, Mongo }`
  - `sealed record PersistenceSelection(PersistenceProvider Provider, string ConnectionString, string? DatabaseName)`
  - `static void HostComposition.ConfigureServices(WebApplicationBuilder builder, PersistenceSelection selection)`
  - `static Task HostComposition.InitializeSchema(WebApplication app, PersistenceSelection selection)`
  - `static void HostComposition.ConfigurePipeline(WebApplication app)`

Task 6's `MongoAppFactory` calls all three directly.

**Context the implementer needs:** read `service/src/Shokunin.Host/Program.cs` end to end first. Its comments carry decisions that must survive the move verbatim: why persistence is not auto-discovered, why configuration is read eagerly before `Build()`, why `HeaderCurrentUser` is registered conditionally rather than branching internally, why FastEndpoints is wired only when a module declares an endpoint, and why the schema-lock variable is explicitly typed as `Medallion.Threading.IDistributedLockProvider`. Move the comments with the code they explain.

Two behavior changes ride along, both deliberate and both from the spec. First, the Postgres advisory lease around the schema-initializer loop becomes conditional: it wraps the loop on the Postgres path only, because a Mongo-configured host could not acquire a lock built from a Postgres connection string, and ADR-0029 already established that Mongo needs no lease (`createIndexes` is idempotent and serialized server-side). Second, the lock substrate is registered through `AddPostgresLocking` or `AddMongoLocking` rather than constructed inline — which points workflow-core's own host-level lock at the data store for the first time, ADR-0025's stated intent.

- [ ] **Step 1: Add the project references**

In `Shokunin.Host.csproj`, add the Mongo counterparts beside the existing Postgres references: `Shokunin.Modules.Definitions.Persistence.Mongo`, `Shokunin.Modules.Workflows.Persistence.Mongo`, `Shokunin.Persistence.Mongo`, and `Shokunin.Locking.Mongo`.

Replace the long `<!-- Task 8 ... -->` comment on the Postgres reference with one that states the new arrangement: both providers are referenced so that `HostComposition` can compose either, selection is still explicit and still made in code at a composition root, never auto-discovered, and exactly one provider is composed per process.

- [ ] **Step 2: Reword the one-store invariant test to match**

`OneStoreInvariantTests` currently argues that the Mongo implementations are unreachable because the host does not reference them. That argument is now false. Rewrite its summary and rename the fact:

```csharp
    [Fact]
    public async Task The_deployed_default_composes_the_EF_Postgres_stores()
```

Keep every assertion. Rewrite the `<summary>` to say: `Program.cs` selects exactly one provider explicitly, and this test asserts that the deployed default is Postgres. Both providers' assemblies are now referenced so `HostComposition` can compose either, so the structural argument that used to back this test is gone; what it still catches is someone reintroducing auto-discovered provider persistence, which would wire two backends into one process.

- [ ] **Step 3: Run it and confirm it still passes**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~OneStoreInvariantTests -maxcpucount:1`
- Expected: PASS. This is the guard rail for the refactor that follows — it must stay green through every later step of this task.

- [ ] **Step 4: Create `HostComposition`**

Move the body of `Program.cs` into it, split at the three natural seams. The provider-dependent registrations are the only genuinely new logic:

```csharp
    private static void AddPersistence(IServiceCollection services, PersistenceSelection selection)
    {
        if (selection.Provider == PersistenceProvider.Postgres)
        {
            services.AddPostgresPersistence(selection.ConnectionString, TimeSpan.FromMilliseconds(250));
            services.AddTriagePostgresPersistence(selection.ConnectionString);
            services.AddDefinitionsPostgresPersistence(selection.ConnectionString);
            services.AddPostgresLocking(selection.ConnectionString);
            return;
        }

        var databaseName = selection.DatabaseName
            ?? throw new InvalidOperationException(
                "Workflows:DatabaseName is required when the Mongo provider is selected.");

        services.AddMongoPersistence(selection.ConnectionString, databaseName, TimeSpan.FromMilliseconds(250));
        services.AddTriageMongoPersistence();
        services.AddDefinitionsMongoPersistence();
        services.AddMongoLocking(selection.ConnectionString, databaseName);
    }
```

and the schema step:

```csharp
    /// <summary>
    /// Runs every registered ISchemaInitializer after Build() and before Run() -- ahead of every
    /// IHostedService, including WorkflowsInitializer, which starts the workflow host.
    /// </summary>
    /// <remarks>
    /// The advisory lease is Postgres-only, and deliberately so. EF Core 8.0.17 has no migration lock
    /// (that arrived in EF Core 9), so concurrent pods must be serialized by us. Mongo needs no lease:
    /// createIndexes is idempotent and serialized server-side (ADR-0029), and a lease built from a
    /// Postgres connection string is one a Mongo-configured host could not acquire at boot anyway.
    /// </remarks>
    public static async Task InitializeSchema(WebApplication app, PersistenceSelection selection)
    {
        if (selection.Provider != PersistenceProvider.Postgres)
        {
            await RunInitializers(app);
            return;
        }

        // The explicit interface type is required, not a style choice.
        // PostgresDistributedSynchronizationProvider exposes only a CreateLock overload taking a
        // PostgresAdvisoryLockKey; IDistributedLockProvider.CreateLock(string) is an explicit interface
        // implementation, and only that path hashes a descriptive name into a 64-bit advisory key.
        Medallion.Threading.IDistributedLockProvider schemaLockProvider =
            new PostgresDistributedSynchronizationProvider(selection.ConnectionString);
        await using (await schemaLockProvider.CreateLock(SchemaBootstrap.LockName)
            .AcquireAsync(TimeSpan.FromSeconds(30), CancellationToken.None))
        {
            await RunInitializers(app);
        }
    }

    private static async Task RunInitializers(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        foreach (var initializer in scope.ServiceProvider.GetServices<ISchemaInitializer>())
        {
            await initializer.Initialize(CancellationToken.None);
        }
    }
```

- [ ] **Step 5: Shrink `Program.cs`**

```csharp
var builder = WebApplication.CreateBuilder(args);

// Read eagerly, synchronously, before Build() -- this matches the contract WorkflowsModule.Register
// already relies on, and is why a WebApplicationFactory-based test injects configuration through
// process environment variables rather than ConfigureAppConfiguration. See SkeletonAppFactory.
var connectionString = builder.Configuration["Workflows:ConnectionString"]
    ?? throw new InvalidOperationException("Workflows:ConnectionString is not configured.");

// The deployable's ONE selected provider, chosen here in code (ADR-0021). There is deliberately no
// Workflows:Provider key: moving this deployment to Mongo is a reviewed one-line edit, not a runtime
// toggle.
var selection = new PersistenceSelection(
    PersistenceProvider.Postgres, connectionString, builder.Configuration["Workflows:DatabaseName"]);

HostComposition.ConfigureServices(builder, selection);

var app = builder.Build();
await HostComposition.InitializeSchema(app, selection);
HostComposition.ConfigurePipeline(app);
app.Run();

public partial class Program;
```

Keep `SchemaBootstrap` where it can be reached from `HostComposition`.

- [ ] **Step 6: Run the service tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1`
- Expected: PASS, unchanged. This refactor must not alter Postgres behavior at all.

- [ ] **Step 7: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "refactor(host): extract HostComposition and make the provider a parameter

Selection stays explicit and in code at a composition root, never
auto-discovered, and exactly one provider is composed per process -- ADR-0021's
decision is unchanged; only its mechanism moves. The schema-bootstrap advisory
lease becomes Postgres-only, because a Mongo host could not acquire a lease
built from a Postgres connection string and needs none (ADR-0029), and the lock
substrate is now selected via AddPostgresLocking/AddMongoLocking rather than
constructed inline."
```

---

## Task 6: `MongoAppFactory` — prove the host boots on Mongo

**Files:**
- Create: `service/tests/Shokunin.IntegrationTests/MongoAppFactory.cs`
- Test: `service/tests/Shokunin.IntegrationTests/BootSmokeTests.cs`

**Interfaces:**
- Consumes: `HostComposition.ConfigureServices/InitializeSchema/ConfigurePipeline` and `PersistenceSelection` from Task 5.
- Produces: `MongoAppFactory` with `Task InitializeAsync()`, `HttpClient CreateClient()`, `IServiceProvider Services`, and `Task DisposeAsync()` — the same surface `SkeletonAppFactory` exposes, so Tasks 8-10 can write one abstract suite over both.

**Context the implementer needs:** `SkeletonAppFactory` derives from `WebApplicationFactory<Program>` and must inject configuration through process environment variables, because `Program.cs` reads configuration eagerly before `Build()` and `ConfigureWebHost` fires too late. `MongoAppFactory` sidesteps that entirely: it never boots `Program`, it builds a `WebApplicationBuilder` itself and calls `HostComposition` directly, so it can pass a `PersistenceSelection` in-process and sets no environment variables at all. Do not make it derive from `WebApplicationFactory`.

Reuse `TriageMongoFixture` for the ephemeral mongod, exactly as `MongoDefinitionStoreTests` does. Copy `SkeletonAppFactory`'s logging-provider removal and its `AggregateException` teardown catch, with their explanatory comments — both are workflow-core teardown facts, not Postgres facts, and both apply here identically.

- [ ] **Step 1: Write the failing test**

Add to `BootSmokeTests.cs`:

```csharp
    [Fact]
    public async Task The_host_boots_on_Mongo_and_serves_health()
    {
        var factory = new MongoAppFactory();
        await factory.InitializeAsync();
        try
        {
            var client = factory.CreateClient();

            var response = await client.GetAsync("/health/live");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_Mongo_host_composes_the_Mongo_stores()
    {
        var factory = new MongoAppFactory();
        await factory.InitializeAsync();
        try
        {
            _ = factory.CreateClient();
            using var scope = factory.Services.CreateScope();

            scope.ServiceProvider.GetRequiredService<IEntityStore>().Should().BeOfType<MongoEntityStore>();
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }
```

- [ ] **Step 2: Run and confirm it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~BootSmokeTests -maxcpucount:1`
- Expected: FAIL — `MongoAppFactory` does not exist.

- [ ] **Step 3: Write `MongoAppFactory`**

```csharp
/// <summary>
/// Boots the service's real composition over an ephemeral mongod, WITHOUT going through Program.
/// </summary>
/// <remarks>
/// SkeletonAppFactory has to inject configuration through process environment variables, because
/// Program.cs reads configuration eagerly before Build() and WebApplicationFactory's ConfigureWebHost
/// hook fires after that read. This factory has no such constraint: it never boots Program, it builds
/// the host itself and hands HostComposition a PersistenceSelection directly. That is why it sets no
/// environment variables, and why the one-live-factory rule SkeletonAppFactory documents does not
/// extend to this type.
/// </remarks>
public sealed class MongoAppFactory : IAsyncLifetime
{
    private readonly TriageMongoFixture _mongo = new();
    private WebApplication? _app;

    public IServiceProvider Services =>
        _app?.Services ?? throw new InvalidOperationException("CreateClient() must be called first.");

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_mongo).InitializeAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddConsole().AddDebug();

        var selection = new PersistenceSelection(
            PersistenceProvider.Mongo, _mongo.ConnectionString, $"shokunin_{Guid.NewGuid():N}");

        HostComposition.ConfigureServices(builder, selection);
        _app = builder.Build();
        await HostComposition.InitializeSchema(_app, selection);
        HostComposition.ConfigurePipeline(_app);
        await _app.StartAsync();
    }

    public HttpClient CreateClient() =>
        (_app ?? throw new InvalidOperationException("InitializeAsync() must be called first."))
            .GetTestClient();

    public async Task DisposeAsync()
    {
        // ... copy SkeletonAppFactory's AggregateException catch and its full explanatory comment:
        // workflow-core 3.14.0 stops its lifecycle event publisher twice by construction, and this is
        // a teardown-only race whose exception type depends on shutdown ordering.
    }
}
```

The `Shokunin.Host` project must expose `HostComposition` and `PersistenceSelection` as `public`, and the test project already references `Shokunin.Host` through `WebApplicationFactory<Program>`. Add `Microsoft.AspNetCore.TestHost` to the test project if `UseTestServer`/`GetTestClient` do not resolve.

- [ ] **Step 4: Run the tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~BootSmokeTests -maxcpucount:1`
- Expected: PASS.

If `InitializeSchema` throws on the Mongo path, the conditional lease from Task 5 is wrong — fix it there rather than special-casing here.

- [ ] **Step 5: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "test(host): boot the service composition on Mongo through MongoAppFactory"
```

---

## Task 7: The Entities module, the catalog read member, and the text resolver

**Files:**
- Create: `service/src/Shokunin.Modules.Entities/Shokunin.Modules.Entities.csproj`
- Create: `service/src/Shokunin.Modules.Entities/EntitiesModule.cs`
- Create: `service/src/Shokunin.Modules.Entities/Domain/EntityId.cs`
- Create: `service/src/Shokunin.Modules.Definitions/CatalogDefinitionTextResolver.cs`
- Modify: `service/src/Shokunin.Modules.Definitions.Contracts/IDefinitionCatalog.cs`
- Modify: `service/src/Shokunin.Modules.Definitions/DefinitionCatalogAdapter.cs`
- Modify: `service/src/Shokunin.Modules.Definitions/DefinitionsModule.cs`
- Modify: `service/src/Shokunin.Host/HostComposition.cs`
- Modify: `service/src/Shokunin.Host/Shokunin.Host.csproj`
- Test: `service/tests/Shokunin.IntegrationTests/EntityIdTests.cs`, `service/tests/Shokunin.IntegrationTests/BootSmokeTests.cs`

**Interfaces:**
- Consumes: `StatechartCatalog` (Task 3), `IStatechartDispatcher` (Task 4), `HostComposition` (Task 5).
- Produces:
  - `IDefinitionCatalog.Read(string id, int? version, CancellationToken ct) -> Task<CatalogEntry?>`
  - `EntityId.Validate(string? id) -> Result<string>`
  - The host resolves `IStatechartDispatcher` and `StatechartCatalog` on both providers.

**Context the implementer needs:** the statechart runtime is registered at the composition root, not in a module, for the same reason provider persistence is: module registrations are auto-discovered, and auto-discovery is what lets a process referencing two providers' assemblies wire two of something into one host.

`ApplyTransitionStep` and `EnterStateStep` must be registered explicitly. `TransitionWorkflow` is hand-built rather than loader-built, so it gets none of the loader's `ValidateStepConstructible` protection — an unregistered DI-dependent step there does not throw, it stalls the workflow instance forever.

`ActivityLifecycleSubscriber.Subscribe()` and `ActivitySweep.Start()` must be called at host start. Without the subscriber, a completed activity workflow never routes its outcome back into the statechart and the entity sits in its activity state forever.

`ArchLayers.txt` needs no edit — its patterns are wildcarded on the layer segment.

- [ ] **Step 1: Write the failing tests**

Create `service/tests/Shokunin.IntegrationTests/EntityIdTests.cs`:

```csharp
using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

public class EntityIdTests
{
    [Theory]
    [InlineData("FEAT-1234")]
    [InlineData("a")]
    public void Accepts_a_domain_meaningful_id(string id) =>
        EntityId.Validate(id).IsSuccess.Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has/slash")]
    public void Rejects_an_unusable_id(string? id)
    {
        var result = EntityId.Validate(id);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void Rejects_an_id_longer_than_two_hundred_characters() =>
        EntityId.Validate(new string('a', 201)).IsSuccess.Should().BeFalse();

    [Fact]
    public void Accepts_an_id_of_exactly_two_hundred_characters() =>
        EntityId.Validate(new string('a', 200)).IsSuccess.Should().BeTrue();
}
```

Add to `BootSmokeTests.cs`, once for each factory:

```csharp
    [Fact]
    public async Task The_host_resolves_the_statechart_dispatcher()
    {
        var factory = new SkeletonAppFactory();
        await ((IAsyncLifetime)factory).InitializeAsync();
        try
        {
            _ = factory.CreateClient();

            factory.Services.GetRequiredService<IStatechartDispatcher>().Should().NotBeNull();
            factory.Services.GetRequiredService<StatechartCatalog>().Should().NotBeNull();
        }
        finally
        {
            await ((IAsyncLifetime)factory).DisposeAsync();
        }
    }
```

- [ ] **Step 2: Run and confirm failure**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter "FullyQualifiedName~EntityIdTests|FullyQualifiedName~BootSmokeTests" -maxcpucount:1`
- Expected: FAIL — the module and the registrations do not exist.

- [ ] **Step 3: Create the module project**

```bash
dotnet new classlib -o service/src/Shokunin.Modules.Entities -f net10.0
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Entities/Shokunin.Modules.Entities.csproj
```

Delete the generated `Class1.cs`. Model the `.csproj` on `Shokunin.Modules.Definitions.csproj`, referencing `Shokunin.SharedKernel`, `Shokunin.Web`, `Shokunin.Modules.Definitions.Contracts`, and the engine's `Shokunin.Statecharts`. It must NOT reference `Shokunin.Modules.Definitions` itself — that is an `SK0008` build error.

- [ ] **Step 4: Write `EntityId`**

```csharp
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// The one guard on a caller-supplied entity id, placed where both providers pass through it.
/// </summary>
/// <remarks>
/// The two providers cap an entity id differently: Postgres at 200 characters through EntityRow's EF
/// mapping, Mongo by the index-key limit on the unique entityId index. Unguarded, a long id is a
/// Postgres 22001 string-data truncation surfacing as a 500, and a clean success on Mongo. A '/' is a
/// separate problem: it breaks the /v1/entities/{id} route.
///
/// The limit counts CHARACTERS, not bytes, deliberately. Both providers clear 200 characters even for
/// multi-byte UTF-8, and rewriting this as a byte count would silently change what passes.
/// </remarks>
public static class EntityId
{
    public const int MaxLength = 200;

    public static Result<string> Validate(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Error.Validation("An entity id is required.");

        if (id.Length > MaxLength)
            return Error.Validation($"An entity id may be at most {MaxLength} characters.");

        if (id.Contains('/'))
            return Error.Validation("An entity id may not contain '/'.");

        return id;
    }
}
```

- [ ] **Step 5: Add `Read` to the catalog contract**

```csharp
    /// <summary>
    /// One version of one definition, or null when it does not exist. A null <paramref name="version"/>
    /// resolves the latest ACTIVE version; an explicit version resolves that exact one, readable even
    /// when deprecated, because an entity pinned to a deprecated version must keep resolving for its
    /// whole life (ADR-0031).
    /// </summary>
    /// <remarks>Returns null rather than throwing, unlike PublishAndRead: this caller has a Result
    /// envelope to map a not-found into, and the boot seeder did not.</remarks>
    Task<CatalogEntry?> Read(string id, int? version, CancellationToken ct);
```

Implement it in `DefinitionCatalogAdapter` over `IDefinitionStore.Latest`/`Get`, mapping a failed `Result` to `null` and a success to `new CatalogEntry(r.Id, r.Version, r.Kind.ToString(), r.Text)`. The adapter will need `IDefinitionStore` injected alongside `DefinitionPublisher`.

- [ ] **Step 6: Write `CatalogDefinitionTextResolver`**

```csharp
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Statecharts.Definition;

namespace Shokunin.Modules.Definitions;

/// <summary>
/// The engine's IDefinitionTextResolver, implemented over this module's own store. Internal on
/// purpose: it is not a cross-module surface, so it needs nothing in Contracts, and the engine never
/// learns that a catalog exists.
/// </summary>
internal sealed class CatalogDefinitionTextResolver(IDefinitionStore store) : IDefinitionTextResolver
{
    public async Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
    {
        var result = await store.Get(definitionId, version, ct);
        return result.IsSuccess ? result.Value!.Text : null;
    }
}
```

Register it in `DefinitionsModule.Register`: `services.AddScoped<IDefinitionTextResolver, CatalogDefinitionTextResolver>();`

- [ ] **Step 7: Register the statechart runtime in `HostComposition`**

`StatechartCatalog` is a singleton but `IDefinitionTextResolver` is scoped (it sits over a scoped store), so the catalog cannot take it by constructor injection — a singleton capturing a scoped service throws under `ValidateScopes`, which `Program.cs` enables deliberately. Resolve the text resolver through a scope inside a small singleton adapter:

```csharp
        // Scope-per-call, never a captured scoped service: StatechartCatalog is a singleton and
        // CatalogDefinitionTextResolver sits over a scoped store. ValidateScopes is on deliberately,
        // so a captured field here would throw at first resolution rather than fail quietly.
        services.AddSingleton<StatechartCatalog>(sp => new StatechartCatalog(
            new ScopedTextResolver(sp.GetRequiredService<IServiceScopeFactory>()),
            sp.GetRequiredService<StatechartLoader>(),
            sp.GetRequiredService<IBinderRegistry>().Resolve("jmespath")));

        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();
        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();
        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();
        services.AddSingleton<ActivitySweep>();
```

`Resolve("jmespath")` is the binder the durable tests use (`DispatcherEpochTests.cs:85`, `new BinderRegistry().Resolve("jmespath")`), and statechart guards are JMESPath by ADR-0017. Confirm the member name against `IBinderRegistry` before writing it.

`ScopedTextResolver` is a small private class in the same file that creates a scope per call and delegates.

- [ ] **Step 8: Start the activity spine and register `TransitionWorkflow`**

`WorkflowsInitializer.StartAsync` already registers `triage-workflow` and calls `host.Start()`. The statechart runtime's registration belongs with it, so add to that method, before `host.Start()`:

```csharp
        // Hand-built, so it gets none of the loader's ValidateStepConstructible protection: an
        // unregistered DI-dependent step here stalls the instance forever instead of throwing.
        // ApplyTransitionStep and EnterStateStep are registered explicitly at the composition root.
        registry.RegisterWorkflow(TransitionWorkflow.Build());
```

and after `host.Start()`:

```csharp
        // Without the subscriber a completed activity workflow never routes its outcome back into the
        // statechart, and the entity sits in its activity state forever with nothing to advance it.
        // The sweep reconciles anything the best-effort subscriber drops.
        activitySubscriber.Subscribe();
        activitySweep.Start();
```

Inject `ActivityLifecycleSubscriber` and `ActivitySweep` into `WorkflowsInitializer`'s primary constructor. Read `ActivitySweep` first and use its actual start member.

- [ ] **Step 9: Reference the new module from the host**

Add a `ProjectReference` to `Shokunin.Modules.Entities` in `Shokunin.Host.csproj`, so `ModuleDiscovery` finds it in the process's `DependencyContext`.

- [ ] **Step 10: Run the tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1`
- Expected: PASS, on both factories.

- [ ] **Step 11: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 12: Commit**

```bash
git add -A
git commit -m "feat(entities): add the Entities module and host the statechart runtime"
```

---

## Task 8: `POST /v1/entities`

**Files:**
- Create: `service/src/Shokunin.Modules.Entities/Domain/EntityCreator.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/EntityContracts.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/CreateEntityEndpoint.cs`
- Modify: `service/src/Shokunin.Modules.Entities/EntitiesModule.cs`
- Test: `service/tests/Shokunin.IntegrationTests/EntityEndpointTests.cs`

**Interfaces:**
- Consumes: `EntityId.Validate` (Task 7), `IDefinitionCatalog.Read` (Task 7), `IStatechartDispatcher.Create(string, string, int, JObject)` (Task 4), `IEntityStore.Load` (engine).
- Produces: `EntityCreator.Create(CreateEntityCommand command, CancellationToken ct) -> Task<Result<EntityInstance>>`, and `sealed record CreateEntityCommand(string? Id, string DefinitionId, int? Version, JObject Data)`. Task 9's reader is separate and shares nothing but the wire types.

**Context the implementer needs:** never write a status code or an `if` for an expected failure in the handler. Return a `Result<T>` and let `SendResultAsync` map it — `ErrorKind.NotFound` to 404, `Validation` to 400, `Conflict` to 409. Use the three-argument `SendResultAsync` overload whose `createdLocation` returns the `Location` value for a 201.

`StatechartCatalog.Get` throws `StatechartLoadException` for an uncompilable definition, including the initial-activity rejection. The creator must catch it and return `Error.Validation`, because a definition the runtime cannot host is a bad request from this caller's point of view, not a server fault.

`IStatechartDispatcher.Create` throws `ConcurrencyException` for a duplicate id and `DataValidationException` for data that fails the schema. Both are modeled errors here: `Conflict` and `Validation` respectively.

- [ ] **Step 1: Write the failing tests**

Create `EntityEndpointTests.cs` as an abstract suite with two subclasses, following the `DefinitionStoreContractTests` pattern:

```csharp
public abstract class EntityEndpointTests
{
    protected abstract Task<HttpClient> NewClient();

    private static readonly string FeatureChart = File.ReadAllText("fixtures/feature.statechart.json");

    private async Task<int> PublishFeatureChart(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart", text = FeatureChart
        });
        response.IsSuccessStatusCode.Should().BeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("version").GetInt32();
    }

    [Fact]
    public async Task Creates_an_entity_pinned_to_the_latest_version()
    {
        var client = await NewClient();
        var version = await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-1",
            definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "high" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Be("/v1/entities/FEAT-1");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("definitionVersion").GetInt32().Should().Be(version);
        body.GetProperty("entityType").GetString().Should().Be("feature");
        body.GetProperty("state").GetString().Should().Be("plan");
        body.GetProperty("status").GetString().Should().Be("WaitingOnHuman");
    }

    [Fact]
    public async Task Rejects_a_duplicate_id_with_409()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);
        var payload = new
        {
            id = "FEAT-DUP",
            definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" }
        };
        (await client.PostAsJsonAsync("/v1/entities", payload)).StatusCode
            .Should().Be(HttpStatusCode.Created);

        var second = await client.PostAsJsonAsync("/v1/entities", payload);

        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Rejects_an_unknown_definition_with_404()
    {
        var client = await NewClient();

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-2", definitionId = "no-such-chart", data = new { }
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rejects_an_unknown_explicit_version_with_404()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-3", definitionId = "feature-statechart", version = 99,
            data = new { title = "x", riskLevel = "low" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rejects_a_workflow_definition_with_400()
    {
        var client = await NewClient();
        await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "some-workflow", kind = "Workflow",
            text = File.ReadAllText("fixtures/triage-workflow.json")
        });

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-4", definitionId = "some-workflow", data = new { }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rejects_data_that_violates_the_data_schema_with_400()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-5", definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "catastrophic" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Rejects_an_id_containing_a_slash_with_400()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);

        var response = await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT/6", definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" }
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}

public class PostgresEntityEndpointTests : EntityEndpointTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override Task<HttpClient> NewClient() => Task.FromResult(_factory.CreateClient());
}

public class MongoEntityEndpointTests : EntityEndpointTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override Task<HttpClient> NewClient() => Task.FromResult(_factory.CreateClient());
}
```

One factory per test class, not per fact: `SkeletonAppFactory` sets process-global environment variables, so exactly one may be live at a time, and this project's `xunit.runner.json` (`parallelizeAssembly: false`, collection parallelism disabled) is what makes that hold. Do not remove or edit that file.

Every fact in the abstract suite therefore shares one database with its siblings, which is why each one uses a distinct entity id (`FEAT-1`, `FEAT-DUP`, `FEAT-2`, and so on) rather than a shared one. `PublishFeatureChart` is content-hash idempotent, so repeated calls across facts return the same version rather than minting new ones.

Copy `feature.statechart.json` from `engine/tests/Shokunin.Statecharts.Durable.Tests/fixtures/` into `service/tests/Shokunin.IntegrationTests/fixtures/` and mark it `CopyToOutputDirectory` in the `.csproj`, matching how the durable test project does it. Copy `triage-workflow.json` the same way, from `service/src/Shokunin.Modules.Workflows/`.

- [ ] **Step 2: Run and confirm failure**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~EntityEndpointTests -maxcpucount:1`
- Expected: FAIL — the route does not exist, so every fact returns 404.

- [ ] **Step 3: Write the wire types**

```csharp
namespace Shokunin.Modules.Entities.Transport;

public sealed class CreateEntityRequest
{
    public string Id { get; set; } = "";
    public string DefinitionId { get; set; } = "";

    /// <summary>Omit to pin the latest ACTIVE version. Supplied, it pins that exact version, which is
    /// readable even when deprecated.</summary>
    public int? Version { get; set; }

    public JsonElement Data { get; set; }
}

public sealed class EntityResponse
{
    public string Id { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public int DefinitionVersion { get; set; }
    public string State { get; set; } = "";
    public string Status { get; set; } = "";
    public long Seq { get; set; }
    public JsonElement? Data { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public static EntityResponse From(EntityInstance e) => new()
    {
        Id = e.Id,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status.ToString(),
        Seq = e.Seq,
        Data = ToJsonElement(e.Data),
        ClosedAt = e.ClosedAt,
    };

    // Bridged once, at the boundary, the same way GetInstanceStatusEndpoint.ToJsonElement does.
    private static JsonElement? ToJsonElement(JObject? data) =>
        data is null ? null : JsonDocument.Parse(data.ToString()).RootElement.Clone();
}
```

Read `GetInstanceStatusEndpoint.ToJsonElement` and match it exactly rather than inventing a second bridge.

- [ ] **Step 4: Write `EntityCreator`**

```csharp
public sealed record CreateEntityCommand(string? Id, string DefinitionId, int? Version, JObject Data);

/// <summary>Resolves the pinned definition, guards the id, and creates the entity through the durable
/// dispatcher. Every expected failure is a modeled Error, never an exception reaching transport.</summary>
public sealed class EntityCreator(
    IDefinitionCatalog catalog,
    StatechartCatalog statecharts,
    IStatechartDispatcher dispatcher,
    IEntityStore entities)
{
    public async Task<Result<EntityInstance>> Create(CreateEntityCommand command, CancellationToken ct)
    {
        var id = EntityId.Validate(command.Id);
        if (!id.IsSuccess) return id.Error!;

        var entry = await catalog.Read(command.DefinitionId, command.Version, ct);
        if (entry is null)
        {
            return Error.NotFound(command.Version is { } v
                ? $"Definition '{command.DefinitionId}' version {v} was not found."
                : $"Definition '{command.DefinitionId}' was not found, or every version of it is deprecated.");
        }

        if (!string.Equals(entry.Kind, "Statechart", StringComparison.OrdinalIgnoreCase))
        {
            return Error.Validation(
                $"Definition '{entry.Id}' is a {entry.Kind}, and only a Statechart can back an entity.");
        }

        try
        {
            // Resolve BEFORE creating, so an uncompilable definition is a 400 rather than a created
            // entity that can never transition. The catalog caches, so the dispatcher's own resolve
            // below costs nothing.
            await statecharts.Get(entry.Id, entry.Version, ct);
            await dispatcher.Create(id.Value!, entry.Id, entry.Version, command.Data);
        }
        catch (StatechartLoadException ex)
        {
            return Error.Validation(ex.Message);
        }
        catch (DataValidationException ex)
        {
            return Error.Validation(ex.Message);
        }
        catch (ConcurrencyException)
        {
            return Error.Conflict($"Entity '{id.Value}' already exists.");
        }

        return entities.Load(id.Value!)!;
    }
}
```

- [ ] **Step 5: Write the endpoint**

```csharp
internal sealed class CreateEntityEndpoint(EntityCreator creator)
    : ResultEndpoint<CreateEntityRequest, EntityResponse>
{
    public override void Configure()
    {
        Post("/v1/entities");
        AllowAnonymous();
    }

    public override async Task HandleAsync(CreateEntityRequest req, CancellationToken ct)
    {
        var command = new CreateEntityCommand(
            req.Id, req.DefinitionId, req.Version, JObject.Parse(req.Data.GetRawText()));

        await SendResultAsync(
            await creator.Create(command, ct),
            EntityResponse.From,
            e => $"/v1/entities/{e.Id}",
            ct);
    }
}
```

Register `EntityCreator` as scoped in `EntitiesModule.Register`.

- [ ] **Step 6: Run the tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~EntityEndpointTests -maxcpucount:1`
- Expected: PASS on both providers.

- [ ] **Step 7: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(entities): add POST /v1/entities"
```

---

## Task 9: `GET /v1/entities/{id}` and `GET /v1/entities/{id}/transitions`

**Files:**
- Create: `service/src/Shokunin.Modules.Entities/Domain/EntityReader.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/GetEntityEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/GetEntityTransitionsEndpoint.cs`
- Modify: `service/src/Shokunin.Modules.Entities/Transport/EntityContracts.cs`
- Modify: `service/src/Shokunin.Modules.Entities/EntitiesModule.cs`
- Test: `service/tests/Shokunin.IntegrationTests/EntityEndpointTests.cs`

**Interfaces:**
- Consumes: `IEntityStore.Load(string)` and `IEntityStore.Log(string)`, `EntityResponse.From` (Task 8).
- Produces: `EntityReader.Get(string id) -> Result<EntityInstance>` and `EntityReader.Transitions(string id) -> Result<IReadOnlyList<TransitionRecord>>`.

**Context the implementer needs:** `IEntityStore.Log` returns an EMPTY LIST for an unknown entity on every provider. Without an existence check the transitions endpoint would answer `200 []`, which quietly asserts that the entity exists and has no history. The existence check is the whole reason `EntityReader.Transitions` exists rather than the endpoint calling the store directly.

- [ ] **Step 1: Write the failing tests**

Add to the abstract `EntityEndpointTests`:

```csharp
    [Fact]
    public async Task Reads_back_a_created_entity()
    {
        var client = await NewClient();
        var version = await PublishFeatureChart(client);
        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-READ", definitionId = "feature-statechart",
            data = new { title = "hello", riskLevel = "high" }
        });

        var response = await client.GetAsync("/v1/entities/FEAT-READ");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("id").GetString().Should().Be("FEAT-READ");
        body.GetProperty("definitionVersion").GetInt32().Should().Be(version);
        body.GetProperty("state").GetString().Should().Be("plan");
        body.GetProperty("seq").GetInt64().Should().Be(0);
        body.GetProperty("data").GetProperty("title").GetString().Should().Be("hello");
    }

    [Fact]
    public async Task Returns_404_for_an_unknown_entity()
    {
        var client = await NewClient();

        (await client.GetAsync("/v1/entities/nope")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Returns_an_empty_transition_list_for_a_freshly_created_entity()
    {
        var client = await NewClient();
        await PublishFeatureChart(client);
        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-LOG", definitionId = "feature-statechart",
            data = new { title = "x", riskLevel = "low" }
        });

        var response = await client.GetAsync("/v1/entities/FEAT-LOG/transitions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Returns_404_for_the_transitions_of_an_unknown_entity()
    {
        var client = await NewClient();

        (await client.GetAsync("/v1/entities/nope/transitions")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }
```

The last fact is the one that matters most. Without the existence check it returns `200 []`, which is the silent wrong answer this endpoint exists to avoid.

- [ ] **Step 2: Run and confirm failure**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~EntityEndpointTests -maxcpucount:1`
- Expected: FAIL — the routes do not exist.

- [ ] **Step 3: Write `EntityReader`**

```csharp
/// <summary>Point reads over the engine's entity store, with not-found modeled as an Error.</summary>
/// <remarks>Transitions exists as a method rather than the endpoint calling IEntityStore.Log directly
/// because Log returns an EMPTY LIST for an unknown entity on every provider. Answering 200 [] there
/// would quietly assert that the entity exists and has no history, so the existence check below is
/// load-bearing rather than defensive.</remarks>
public sealed class EntityReader(IEntityStore entities)
{
    public Result<EntityInstance> Get(string id) =>
        entities.Load(id) is { } e ? e : Error.NotFound($"Entity '{id}' was not found.");

    public Result<IReadOnlyList<TransitionRecord>> Transitions(string id) =>
        entities.Load(id) is null
            ? Error.NotFound($"Entity '{id}' was not found.")
            : Result<IReadOnlyList<TransitionRecord>>.Success(entities.Log(id));
}
```

- [ ] **Step 4: Add the transition wire type**

```csharp
public sealed class TransitionResponse
{
    public long Seq { get; set; }
    public string From { get; set; } = "";
    public string Event { get; set; } = "";
    public string? Guard { get; set; }
    public string To { get; set; } = "";
    public string? By { get; set; }
    public DateTimeOffset At { get; set; }

    public static TransitionResponse From(TransitionRecord r) => new()
    {
        Seq = r.Seq, From = r.From, Event = r.Event, Guard = r.Guard,
        To = r.To, By = r.By, At = r.At,
    };
}
```

Read `TransitionRecord`'s positional members before writing this and match the real names. Its `PseudoKey` id is deliberately absent from the wire type: it is a storage key, not something a caller correlates on.

- [ ] **Step 5: Write both endpoints**

```csharp
public sealed class GetEntityRequest
{
    public string Id { get; set; } = "";
}

internal sealed class GetEntityEndpoint(EntityReader reader)
    : ResultEndpoint<GetEntityRequest, EntityResponse>
{
    public override void Configure()
    {
        Get("/v1/entities/{id}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetEntityRequest req, CancellationToken ct) =>
        await SendResultAsync(reader.Get(req.Id), EntityResponse.From, ct);
}

internal sealed class GetEntityTransitionsEndpoint(EntityReader reader)
    : ResultEndpoint<GetEntityRequest, IReadOnlyList<TransitionResponse>>
{
    public override void Configure()
    {
        Get("/v1/entities/{id}/transitions");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetEntityRequest req, CancellationToken ct) =>
        await SendResultAsync(
            reader.Transitions(req.Id),
            records => records.Select(TransitionResponse.From).ToList(),
            ct);
}
```

`GetEntityRequest` has one public property, so it does not hit the parameterless-GET Swagger trap and needs no `ExcludeFromDescription`.

Register `EntityReader` as scoped in `EntitiesModule.Register`.

- [ ] **Step 6: Run the tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~EntityEndpointTests -maxcpucount:1`
- Expected: PASS on both providers.

- [ ] **Step 7: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(entities): add GET /v1/entities/{id} and its transition history"
```

---

## Task 10: The end-to-end walk and the pinning proof

**Files:**
- Create: `service/tests/Shokunin.IntegrationTests/StatechartWalkTests.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj` (stub activity definitions as content)

**Interfaces:**
- Consumes: everything from Tasks 1-9.
- Produces: no production code. This task is proof, and if it needs production changes to pass, those are defects the earlier tasks missed.

**Context the implementer needs:** `feature.statechart.json`'s `build` state declares activity `build-wf`, which does not exist as a workflow definition anywhere in the service. `EnterStateStep` launches the target state's activity AFTER `ApplyTransitionStep` has committed the write, and both steps are `ErrorBehavior = Terminate`, so an unregistered activity id leaves the entity persisted in `build` with status `InProgress` and nothing running — a silent stall.

Register stub `build-wf`, `test-wf`, and `deploy-wf` workflow definitions **in the test host only**, never in `Shokunin.Host`. That is the entire reason this slice boot-seeds no statechart: keeping the fixture and its stubs out of the deployed host means the stall cannot ship.

A stub is a one-step workflow whose body returns immediately. Model it on the smallest definition in `service/src/Shokunin.Modules.Workflows/triage-workflow.json` — a single `noop` step with no `waitFor` — published through `POST /v1/definitions` as a `Workflow` and registered into `IWorkflowRegistry` by the test, the same way `WorkflowsInitializer` registers `triage-workflow`.

Any wait for the walk to complete is a COMPLETION wait, so it scales: wrap it in `TestTimeouts.ToFinish(...)`. Do not scale a window asserting that something did NOT happen.

- [ ] **Step 1: Write the walk test**

```csharp
public abstract class StatechartWalkTests
{
    protected abstract Task<(HttpClient Client, IServiceProvider Services)> NewHost();

    [Fact]
    public async Task An_entity_created_over_HTTP_transitions_and_records_its_history()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-WALK", definitionId = "feature-statechart",
            data = new { title = "walk", riskLevel = "low" }
        });

        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("FEAT-WALK", new StateEvent("prd.approved", null, "tester"));

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-WALK/transitions");
        transitions.GetArrayLength().Should().BeGreaterThan(0);
        transitions[0].GetProperty("from").GetString().Should().Be("plan");
        transitions[0].GetProperty("event").GetString().Should().Be("prd.approved");
        transitions[0].GetProperty("to").GetString().Should().Be("build");

        var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-WALK");
        entity.GetProperty("state").GetString().Should().Be("build");
    }

    [Fact]
    public async Task A_republished_definition_does_not_move_a_live_entity()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        await client.PostAsJsonAsync("/v1/entities", new
        {
            id = "FEAT-PIN", definitionId = "feature-statechart",
            data = new { title = "pin", riskLevel = "low" }
        });
        var created = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-PIN");
        var pinnedVersion = created.GetProperty("definitionVersion").GetInt32();

        // Version 2 renames the target of prd.approved from "build" to "review". An entity pinned to
        // version 1 must keep routing to "build".
        await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart", text = FeatureChartV2
        });

        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("FEAT-PIN", new StateEvent("prd.approved", null, "tester"));

        var after = await client.GetFromJsonAsync<JsonElement>("/v1/entities/FEAT-PIN");
        after.GetProperty("definitionVersion").GetInt32().Should().Be(pinnedVersion);
        after.GetProperty("state").GetString().Should().Be("build");
    }
}

public class PostgresStatechartWalkTests : StatechartWalkTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost()
    {
        var client = _factory.CreateClient();
        return Task.FromResult((client, _factory.Services));
    }
}

public class MongoStatechartWalkTests : StatechartWalkTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost()
    {
        var client = _factory.CreateClient();
        return Task.FromResult((client, _factory.Services));
    }
}
```

Write `FeatureChartV2` as an inline `const string` in this file — `feature.statechart.json` with `prd.approved` routed to a new `review` state instead of `build`, and `review` given no activity. Read `StateEvent`'s real constructor before writing the `Dispatch` calls and match it.

- [ ] **Step 2: Run and confirm failure**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~StatechartWalkTests -maxcpucount:1`
- Expected: FAIL.

- [ ] **Step 3: Write the stub-registration helper**

```csharp
    private const string StubActivity = """
    {
      "id": "PLACEHOLDER",
      "version": 1,
      "steps": [ { "id": "done", "stepType": "noop" } ]
    }
    """;

    /// <summary>
    /// Publishes the statechart and registers stub workflows for the activities it names.
    /// </summary>
    /// <remarks>
    /// The stubs exist in the TEST host only, never in Shokunin.Host. feature.statechart.json's build
    /// state declares activity "build-wf", and EnterStateStep launches a target state's activity AFTER
    /// ApplyTransitionStep has already committed the write, with both steps ErrorBehavior=Terminate --
    /// so an unregistered activity id leaves the entity persisted in "build", InProgress, with nothing
    /// running. That is why this slice boot-seeds no statechart: keeping the fixture and its stubs out
    /// of the deployed host means that silent stall cannot ship.
    /// </remarks>
    private static async Task PublishFeatureChartAndStubs(HttpClient client, IServiceProvider services)
    {
        var registry = services.GetRequiredService<IWorkflowRegistry>();
        var loader = services.GetRequiredService<ShokuninDefinitionLoader>();

        foreach (var activityId in new[] { "build-wf", "test-wf", "deploy-wf" })
        {
            if (registry.GetDefinition(activityId, 1) is not null) continue;
            registry.RegisterWorkflow(loader.Load(StubActivity.Replace("PLACEHOLDER", activityId)));
        }

        var response = await client.PostAsJsonAsync("/v1/definitions", new
        {
            id = "feature-statechart", kind = "Statechart",
            text = File.ReadAllText("fixtures/feature.statechart.json")
        });
        response.IsSuccessStatusCode.Should().BeTrue();
    }
```

Read `IWorkflowRegistry`'s real members before writing the already-registered guard — if it has no `GetDefinition` overload that returns null for a missing id, track the registered ids in a `static HashSet<string>` on the test class instead. Re-registering the same id twice in one host throws, and every fact in this suite shares one host.

Also read `StepTypeRegistry` in `WorkflowsModule` and confirm `"noop"` is a registered step type. If it is not, use one that is — `"noop-route"` with a `default` target, or whichever the triage workflow's `wait` step uses.

- [ ] **Step 4: Make the walk pass**

Diagnose failures rather than adjusting assertions. If the entity reaches `build` but the test hangs, the activity spine is not started — check Task 7 Step 8. If the entity never leaves `plan`, the dispatcher's resolve is wrong — check Task 4. If the transition commits but `GET /transitions` returns an empty list, the log append and the entity write have come apart — check that `SaveWithLog` is still the single call.

- [ ] **Step 5: Run the tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~StatechartWalkTests -maxcpucount:1`
- Expected: PASS on both providers.

- [ ] **Step 6: Run the whole solution**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 7: Commit**

```bash
git add -A
git commit -m "test(entities): walk a statechart end to end on both providers, and prove the pin holds"
```

---

## Task 11: Codegen, ADR, and documentation

**Files:**
- Create: `docs/adr/0032-statechart-runtime-hosting.md`
- Modify: `ROADMAP.md`, `CLAUDE.md`, `NOTES.md`
- Modify: `tools/codegen/openapi.json`, `clients/typescript/` (generated)

- [ ] **Step 1: Regenerate the client**

```bash
docker compose up -d
bun run codegen
```

The host reads `Workflows:ConnectionString` eagerly and runs every schema initializer before serving, so a live Postgres must be up first.

- [ ] **Step 2: Confirm the three new endpoints appear**

Read `tools/codegen/openapi.json` and confirm `/v1/entities`, `/v1/entities/{id}`, and `/v1/entities/{id}/transitions` are present with the statuses the plan specifies.

Note the known defect rather than fixing it here: `EntityResponse.Data` is a `JsonElement?`, whose schema carries no `type` keyword, so the generated TypeScript types it as `void | null`. The wire format is correct; only the generated type is not. This is the tracked item ROADMAP already carries from the chassis slice, and this endpoint is its second instance.

- [ ] **Step 3: Write ADR-0032**

Cover, each with its reasoning: definition resolution and the immutability-justified cache; the pin and its `init`-only shape; the initial-activity fail-fast moving from host boot to definition compile; the provider-selectable composition root as an amendment to ADR-0021's mechanism rather than a supersession of its decision; the conditional schema lease; the deliberate adoption of ADR-0025's lock substrate; `EntityDocument` moving off `_id`, the driver's `IdMemberConvention` as the actual hazard, the natural-key reasoning, and — in Consequences — the resulting asymmetry with `TransitionDocument`, which keeps `[BsonId]` per ADR-0030; and the entity id guard.

Include the recorded disagreement: leaving `_id` driver-generated means the store assigns a value nothing reads, which `SK0007` cannot see because the violation is a missing member rather than an `ObjectId`-typed one. State it as a consequence, not a complaint.

- [ ] **Step 4: Update `ROADMAP.md`**

Mark Slice 2 complete with what it cost and what Slice 3 inherits. Correct the two predictions this slice disproved: `GET /v1/entities/{id}` did not inherit the not-found problem, and the entity id guard landed here rather than in Slice 4. Record that `OneStoreInvariantTests`' structural argument weakened, and that no HTTP event dispatch exists yet.

- [ ] **Step 5: Update `CLAUDE.md` and `NOTES.md`**

`CLAUDE.md`: add `Workflows:DatabaseName` to the configuration table; note that the host now composes through `HostComposition` and that both providers' assemblies are referenced; note that the Mongo `entities` unique index is a correctness dependency, not an optimization.

`NOTES.md`: document registering the statechart runtime — that `ApplyTransitionStep`/`EnterStateStep` need explicit registration because `TransitionWorkflow` is hand-built, and that `ActivityLifecycleSubscriber.Subscribe()` and `ActivitySweep.Start()` must be called or activity outcomes never come back.

- [ ] **Step 6: Full verification**

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS.

- Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 7: Commit and open the pull request**

```bash
git add -A
git commit -m "docs(adr): record statechart runtime hosting and point reads (ADR-0032)"
git push -u origin feat/slice-2-runtime-hosting
gh pr create --title "feat(entities): runtime hosting and point reads (Slice 2)" --body "..."
```
