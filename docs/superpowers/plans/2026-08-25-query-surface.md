# Slice 4 Query Surface Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a cross-provider query surface — `GET /v1/entities` with keyset paging and filters, and the same paging idiom retrofitted onto `GET /v1/definitions` — so a caller can discover what exists instead of only reading one thing by id.

**Architecture:** A new engine-level `IEntityQuery` port sits beside `IEntityStore` in `Shokunin.Statecharts.Runtime`, implemented on the EF, Mongo, and in-memory adapters and proven by one shared contract test run against all three. Paging is keyset on a composite `(CreatedUtc, Id)` key; the port speaks typed keyset positions and the opaque base64 wire cursor lives in `Shokunin.Web`, so no store ever sees a cursor string. The catalog's in-memory latest-per-id fold is replaced by a translatable group-max join that pushes filters, ordering, and the limit into the database.

**Tech Stack:** .NET 10 (SDK pinned to 10.0.102 by `global.json`), EF Core 8.0.17 (pinned by workflow-core's graph — EF 9/10 features are unavailable), Npgsql, MongoDB C# driver, FastEndpoints, xUnit, FluentAssertions, Testcontainers.PostgreSql, EphemeralMongo.

**Spec:** `docs/superpowers/specs/2026-08-25-query-surface-design.md`

**Supporting probe:** `docs/superpowers/plans/reports/2026-08-25-ef8-group-max-probe.md` — proves the group-max join translates on EF Core 8 with no raw SQL, and records the generated SQL.

## Global Constraints

- **Every build and test command passes `-maxcpucount:1`.** `dotnet test Shokunin.sln -maxcpucount:1`. This is load-bearing, not stylistic: without it MSBuild runs one vstest invocation per test project in parallel and the Mongo-backed and Postgres-backed suites contend. `test.runsettings`' `MaxCpuCount` does not substitute for it.
- **Never fork workflow-core.** Every customization goes through public extension points.
- **US English everywhere** — docs, commits, comments, identifiers, user-facing strings.
- **Conventional Commits:** `type(scope): subject`.
- **Markdown is one line per paragraph.** Never hard-wrap to a column width. A PostToolUse hook (`.claude/hooks/check-hard-wraps.ts`) fails the edit and names offending lines.
- **TDD.** Failing test first, then implementation. No production code without a test driving it.
- **Adding a table, column, or index means adding an EF migration.** A model edit without a migration produces nothing on any database that already exists, and `dotnet ef migrations has-pending-model-changes` does not exist on EF Core 8.
- **A context's migrations live in that context's own migrations assembly**, addressed by the constants on `StatechartSchema` / `DefinitionsSchema`, never by string literals at a call site.
- **Store-assigned identity is a build error** (`SK0007`). Never add `ValueGeneratedOnAdd`, `UseIdentityColumn`, `UseSerialColumn`, `UseHiLo`, or a `MongoDB.Bson.ObjectId`-typed member.
- **Endpoints must derive from `ResultEndpoint`** (`SK0001`) on a versioned string-literal route (`SK0003`). Both are build errors.
- **Postgres must be running for anything that touches the host or codegen:** `docker compose up -d`.
- **Timeouts:** any new bounded completion poll uses `TestTimeouts.ToFinish(...)` from `engine/tests/Shokunin.TestSupport`, never a hand-rolled deadline.

---

## File Structure

**Engine — new files**

- `engine/src/Shokunin.Statecharts/Runtime/IEntityQuery.cs` — the port plus its query, key, and page records, and the `EntitySort` / `SortOrder` enums.
- `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityQuery.cs` — the in-memory implementation, ordinal-ordered.
- `engine/src/Shokunin.Persistence.EntityFramework/EfEntityQuery.cs` — the EF implementation.
- `engine/src/Shokunin.Persistence.Mongo/MongoEntityQuery.cs` — the Mongo implementation.
- `engine/tests/Shokunin.Persistence.Contract.Tests/EntityQueryContractTests.cs` — the shared behavior suite.
- `engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresEntityQueryTests.cs` — Postgres subclass.
- `engine/tests/Shokunin.Persistence.Mongo.Tests/MongoEntityQueryTests.cs` — Mongo subclass.
- `engine/tests/Shokunin.Statecharts.Tests/InMemoryEntityQueryTests.cs` — in-memory subclass.
- `engine/src/Shokunin.Persistence.Postgres/Migrations/*_AddEntityCreatedUtcAndIdCollation.cs` — generated.

**Engine — modified**

- `engine/src/Shokunin.Statecharts/Runtime/EntityInstance.cs` — adds `CreatedUtc`.
- `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs` — exposes its backing dictionary to `InMemoryEntityQuery`.
- `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs:66` and `engine/src/Shokunin.Statecharts/Runtime/StatechartRuntime.cs:54` — set `CreatedUtc`.
- `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs` — `EntityRow.CreatedUtc`, the `(created_utc, id)` index, the `C` collation on `Id`.
- `engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs:173-197` — `ToInstance` / `ToRow` carry `CreatedUtc`.
- `engine/src/Shokunin.Persistence.Mongo/EntityDocument.cs` and `MongoEntityStore.cs:142-166` — the same.
- `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs` — the `(createdAt, entityId)` index.
- 17 test files under `engine/tests/` — mechanical `CreatedUtc` initializers.

**Service — new files**

- `service/src/Shokunin.Web/Cursor.cs` — the opaque cursor codec.
- `service/src/Shokunin.Modules.Entities/Domain/EntityLister.cs`
- `service/src/Shokunin.Modules.Entities/Transport/ListEntitiesEndpoint.cs`
- `service/src/Shokunin.Modules.Definitions/Domain/DefinitionId.cs`
- `service/tests/Shokunin.IntegrationTests/CursorCodecTests.cs`
- `service/tests/Shokunin.IntegrationTests/ListEntitiesTests.cs`
- `service/tests/Shokunin.IntegrationTests/DefinitionIdGuardTests.cs`
- `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Migrations/*_AddDefinitionIdCollation.cs` — generated.

**Service — modified**

- `service/src/Shokunin.Modules.Entities/Transport/EntityContracts.cs` — adds `EntitySummaryResponse`, `ListEntitiesRequest`, `ListEntitiesResponse`.
- `service/src/Shokunin.Modules.Definitions/Domain/DefinitionRecords.cs` — `DefinitionQuery` grows, `DefinitionKey` and `DefinitionPage` appear.
- `service/src/Shokunin.Modules.Definitions/Domain/IDefinitionStore.cs` — `List` returns `Task<DefinitionPage>`.
- `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/PgDefinitionStore.cs:107-127` and `.Mongo/MongoDefinitionStore.cs:99-127` — the rewrite.
- `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDbContext.cs` — the `C` collation on `Id`.
- `service/src/Shokunin.Modules.Definitions/Transport/ListDefinitionsEndpoint.cs` and its contracts.
- `service/src/Shokunin.Modules.Definitions/Domain/DefinitionPublisher.cs` — the id guard.
- `service/tests/Shokunin.IntegrationTests/Fakes/FakeDefinitionStore.cs`, `DefinitionStoreContractTests.cs`, `OpenApiDocumentTests.cs`, `StatechartModelDriftTests.cs`, `DefinitionsModelDriftTests.cs`.

**Docs**

- `docs/adr/0034-query-surface.md` — new.
- `ROADMAP.md`, `NOTES.md`, `CLAUDE.md` — updated in the final task.
- `tools/codegen/openapi.json`, `clients/typescript/` — regenerated.

---

## Task 1: `CreatedUtc` on the entity, end to end

Schema first. Everything downstream reads this column, and a migration discovered late is the expensive one.

**Files:**
- Modify: `engine/src/Shokunin.Statecharts/Runtime/EntityInstance.cs`
- Modify: `engine/src/Shokunin.Statecharts/Durable/StatechartDispatcher.cs` (around line 66)
- Modify: `engine/src/Shokunin.Statecharts/Runtime/StatechartRuntime.cs` (around line 54)
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs`
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/EntityDocument.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoEntityStore.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs`
- Modify: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`
- Modify: 17 further test files listed by the grep in Step 4
- Test: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`, `engine/tests/Shokunin.Persistence.Postgres.Tests/StatechartModelDriftTests.cs`

**Interfaces:**
- Consumes: nothing — first task.
- Produces: `EntityInstance.CreatedUtc` (`required DateTime`, UTC), `EntityRow.CreatedUtc` (`DateTime`), `EntityDocument.CreatedUtc` (`DateTime`, Bson element `createdAt`), the Postgres index `ix_entities_created_utc_id` on `(created_utc, id)`, the Mongo index `ix_entities_created_at_entity_id` on `{createdAt: -1, entityId: 1}`.

- [ ] **Step 1: Write the failing round-trip fact**

Add to `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs`:

```csharp
    [Fact]
    public void Create_then_load_round_trips_created_utc()
    {
        var s = NewStore();
        var created = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "f",
            DefinitionId = "test-def",
            DefinitionVersion = 1,
            State = "a",
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = created
        });

        // Round-tripped to the second. Providers differ in sub-microsecond precision (Postgres
        // timestamp is microsecond-resolution, BSON UTC datetime is millisecond-resolution), so an
        // exact-tick assertion would pass on one provider and fail on the other for a reason that
        // has nothing to do with the behavior under test.
        s.Load("e1")!.CreatedUtc.Should().BeCloseTo(created, TimeSpan.FromSeconds(1));
    }
```

- [ ] **Step 2: Run it and confirm it fails to compile**

```bash
dotnet build engine/tests/Shokunin.Persistence.Contract.Tests -maxcpucount:1
```

Expected: FAIL — `'EntityInstance' does not contain a definition for 'CreatedUtc'`.

- [ ] **Step 3: Add the domain member**

In `engine/src/Shokunin.Statecharts/Runtime/EntityInstance.cs`, immediately after the `DefinitionVersion` property:

```csharp
    /// <summary>When this entity was created, in UTC. Set once at creation and never rewritten.
    /// DateTime rather than DateTimeOffset, matching the UTC-DateTime convention the rest of this
    /// codebase uses (CommandRecord, DefinitionRecord); the sibling ClosedAt is DateTimeOffset? and
    /// is the known odd one out, deliberately left alone by the slice that added this member.
    /// Required rather than defaulted to DateTime.UtcNow: a default would let a provider adapter
    /// silently forget to map the stored value and return "now" instead of the truth, where required
    /// makes that omission a compile error in ToInstance.</summary>
    public required DateTime CreatedUtc { get; init; }
```

- [ ] **Step 4: Fix every construction site**

Find them all — target-typed `new()` sites will surface as compiler errors rather than through this grep, which is why the build in Step 6 is the real gate:

```bash
grep -rn "new EntityInstance" --include=*.cs engine service | grep -v artifacts
```

For the two production sites, add `CreatedUtc = DateTime.UtcNow,` to the initializer. `StatechartDispatcher.cs` around line 66 and `StatechartRuntime.cs` around line 54. No clock abstraction is introduced — this repository has none, and `PgDefinitionStore` and `MongoDefinitionStore` already set their own `CreatedUtc` with `DateTime.UtcNow` at the same kind of call site.

For every test site, add `CreatedUtc = DateTime.UtcNow,`. Where a test needs deterministic ordering it will set an explicit value; none do yet.

For the two adapter mappers, carry the value through. In `EfEntityStore.cs`, add `CreatedUtc = r.CreatedUtc` to `ToInstance` and `CreatedUtc = e.CreatedUtc` to `ToRow`. In `MongoEntityStore.cs`, add `CreatedUtc = d.CreatedUtc` to `ToInstance` and `CreatedUtc = e.CreatedUtc` to `ToDocument`.

- [ ] **Step 5: Add the stored shapes and their indexes**

In `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs`, add to `EntityRow`:

```csharp
    public DateTime CreatedUtc { get; set; }
```

and inside the `EntityRow` mapping block, after the `Data` property configuration:

```csharp
            b.Property(e => e.CreatedUtc).IsRequired();

            // Serves the default (CreatedUtc, Id) keyset walk. Deliberately ONE index, not one per
            // filter combination: a selective type filter walks this index in order and discards
            // non-matching rows, which is the accepted trade recorded in the slice's design under
            // "Known limits".
            b.HasIndex(e => new { e.CreatedUtc, e.Id }).HasDatabaseName("ix_entities_created_utc_id");
```

In `engine/src/Shokunin.Persistence.Mongo/EntityDocument.cs`, after the `DefinitionVersion` member:

```csharp
    [BsonElement("createdAt")]
    public DateTime CreatedUtc { get; set; }
```

In `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs`, inside `Initialize`, after the unique `entityId` index:

```csharp
        // The (createdAt, entityId) pair matching the EF model's ix_entities_created_utc_id. Descending
        // on createdAt because newest-first is the default order; the entityId tiebreak is ascending on
        // both providers so a composite keyset cursor walks them identically.
        await database.GetCollection<EntityDocument>("entities").Indexes.CreateOneAsync(
            new CreateIndexModel<EntityDocument>(
                Builders<EntityDocument>.IndexKeys.Descending(e => e.CreatedUtc).Ascending(e => e.EntityId),
                new CreateIndexOptions { Name = "ix_entities_created_at_entity_id" }),
            cancellationToken: ct);
```

- [ ] **Step 6: Build the solution and fix the remaining compile errors**

```bash
dotnet build Shokunin.sln -maxcpucount:1
```

Expected: initially FAIL, listing every unfixed `EntityInstance` initializer including target-typed `new()` sites. Fix each by adding `CreatedUtc`. Repeat until the build is clean. This build is the completeness gate for Step 4, not the grep.

- [ ] **Step 7: Generate the Postgres migration**

```bash
docker compose up -d
dotnet ef migrations add AddEntityCreatedUtc --project engine/src/Shokunin.Persistence.Postgres
```

The `--msbuildprojectextensionspath` workaround is NOT needed here: `Shokunin.Persistence.Postgres` already has generated migrations, and the `MSB4057` failure only affects a project `dotnet-ef` has never run against.

- [ ] **Step 8: Edit the generated migration so existing rows get a value**

EF generates `AddColumn<DateTime>(... nullable: false)`, which fails on a table with rows. Open the generated `Up` method and give the column a temporary default, then drop it, so existing rows receive migration time and future rows must supply their own:

```csharp
            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedUtc",
                table: "entities",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            // The default exists only to backfill rows that predate this column, and is dropped
            // immediately so the application must supply a real value on every future insert. Rows
            // backfilled here carry migration time rather than their true creation time: a bounded
            // lie, acceptable ONLY because no deployment of this system exists. That exemption
            // expires the day one does.
            migrationBuilder.Sql(@"ALTER TABLE entities ALTER COLUMN ""CreatedUtc"" DROP DEFAULT;");
```

- [ ] **Step 9: Run the store contract suites**

```bash
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1
dotnet test engine/tests/Shokunin.Persistence.Mongo.Tests -maxcpucount:1
```

Expected: PASS, including the new `Create_then_load_round_trips_created_utc` on both providers and the existing `StatechartModelDriftTests` fact, which is what proves the migration and the model agree about the new column and index.

- [ ] **Step 10: Commit**

```bash
git add -A
git commit -m "feat(statecharts): record entity creation time

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 2: Pin string ordering to byte order on every provider

The subtlest change in the slice. Read the spec's "String ordering is pinned to byte order on every provider" section before starting.

**Files:**
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs`
- Modify: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDbContext.cs`
- Create: migrations in `engine/src/Shokunin.Persistence.Postgres/Migrations/` and `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Migrations/`
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/StatechartModelDriftTests.cs` and `service/tests/Shokunin.IntegrationTests/DefinitionsModelDriftTests.cs` (both already exist and need no edit — they assert the model matches the migrations)

**Interfaces:**
- Consumes: Task 1's `entities` table shape.
- Produces: `entities."Id"` and `definitions."Id"` declared `COLLATE "C"`, so byte order governs both index order and `ORDER BY`.

- [ ] **Step 1: Declare the collation on both contexts**

In `StatechartDbContext.OnModelCreating`, change the `Id` property line inside the `EntityRow` block to:

```csharp
            // COLLATE "C" is byte order, and it is a CORRECTNESS requirement rather than a
            // performance one. Id is the keyset tiebreak. Postgres' default database collation is
            // locale-aware (punctuation-insensitive, with its own case-folding rules) while Mongo
            // sorts strings by binary byte order, so "A-b" and "Ab" order differently on the two
            // providers. A cursor walk over an order the two providers disagree about skips or
            // repeats rows on one of them. Declared as a COLUMN collation, not in ORDER BY: column
            // collation makes the INDEX byte-ordered so the keyset walk still rides it, where
            // collating only in ORDER BY produces an index the sort cannot use and a silent sort node.
            b.Property(e => e.Id).HasMaxLength(200).UseCollation("C").IsRequired();
```

In `DefinitionsDbContext.OnModelCreating`, make the identical change to its `Id` property:

```csharp
            // See StatechartDbContext's EntityRow.Id for why this is byte order and why it is a
            // column collation rather than an ORDER BY collation. Same reasoning, same hazard: Id is
            // the keyset tiebreak for this table's paging too.
            b.Property(r => r.Id).HasMaxLength(200).UseCollation("C").IsRequired();
```

- [ ] **Step 2: Generate both migrations**

```bash
docker compose up -d
dotnet ef migrations add AddEntityIdCollation --project engine/src/Shokunin.Persistence.Postgres
dotnet ef migrations add AddDefinitionIdCollation --project service/src/Shokunin.Modules.Definitions.Persistence.Postgres
```

- [ ] **Step 3: Read the generated migrations before trusting them**

Both should emit `AlterColumn<string>(... collation: "C", oldCollation: null)`. On `definitions` this rebuilds the `(Id, Version)` primary key index, because changing a column's collation invalidates every index that orders by it. That is expected and correct. Confirm the generated `Down` restores the previous collation; if EF emitted a `Down` that drops the column rather than altering it, hand-correct it to an `AlterColumn` with `collation: null`.

- [ ] **Step 4: Run the drift gates**

```bash
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1 --filter "FullyQualifiedName~StatechartModelDriftTests"
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~DefinitionsModelDriftTests"
```

Expected: PASS. These are the facts that prove the collation actually reached a migration rather than living only in `OnModelCreating`, which is the exact silent-drift class `EfModelDriftGate` exists for.

- [ ] **Step 5: Run both full store suites**

```bash
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1
```

Expected: PASS. Nothing should change behaviorally yet — no query orders by `Id` in the database at this point. A failure here means the collation change broke an existing index or lookup, and must be understood rather than worked around.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "feat(persistence): pin id column ordering to byte order

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 3: The `IEntityQuery` port and its in-memory implementation

**Files:**
- Create: `engine/src/Shokunin.Statecharts/Runtime/IEntityQuery.cs`
- Create: `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityQuery.cs`
- Modify: `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs`
- Create: `engine/tests/Shokunin.Statecharts.Tests/InMemoryEntityQueryTests.cs`

**Interfaces:**
- Consumes: `EntityInstance.CreatedUtc` from Task 1.
- Produces: `IEntityQuery.Query(EntityQuery, CancellationToken) -> Task<EntityPage>`; records `EntityKey(DateTime CreatedUtc, string Id)`, `EntityQuery(string? EntityType, string? State, EntityStatus? Status, EntitySort Sort, SortOrder Order, EntityKey? After, int Limit)`, `EntityPage(IReadOnlyList<EntityInstance> Items, EntityKey? Next)`; enums `EntitySort { CreatedUtc, Id }` and `SortOrder { Asc, Desc }`. Tasks 4, 5, and 7 all bind to these exact names.

- [ ] **Step 1: Write the failing in-memory tests**

Create `engine/tests/Shokunin.Statecharts.Tests/InMemoryEntityQueryTests.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Tests;

/// <summary>
/// The in-memory adapter's own IEntityQuery facts. The cross-provider behavior suite
/// (EntityQueryContractTests) covers the real backends; this proves the in-memory implementation
/// agrees with them, so a runtime test written against InMemoryEntityStore does not meet a
/// NotImplementedException.
/// </summary>
public class InMemoryEntityQueryTests
{
    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (InMemoryEntityStore Store, InMemoryEntityQuery Query) NewPair(
        params (string Id, string Type, string State, EntityStatus Status, int MinutesOld)[] seed)
    {
        var store = new InMemoryEntityStore();
        foreach (var s in seed)
        {
            store.Create(new EntityInstance
            {
                Id = s.Id,
                EntityType = s.Type,
                DefinitionId = "d",
                DefinitionVersion = 1,
                State = s.State,
                Status = s.Status,
                Data = new JObject(),
                Seq = 0,
                CreatedUtc = Base.AddMinutes(s.MinutesOld)
            });
        }

        return (store, new InMemoryEntityQuery(store));
    }

    private static EntityQuery Q(
        string? type = null,
        string? state = null,
        EntityStatus? status = null,
        EntitySort sort = EntitySort.CreatedUtc,
        SortOrder order = SortOrder.Desc,
        EntityKey? after = null,
        int limit = 50) => new(type, state, status, sort, order, after, limit);

    [Fact]
    public async Task Newest_first_is_the_default_order()
    {
        var (_, q) = NewPair(
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("b", "t", "s", EntityStatus.InProgress, 3),
            ("c", "t", "s", EntityStatus.InProgress, 2));

        var page = await q.Query(Q(), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("b", "c", "a");
    }

    [Fact]
    public async Task Filters_are_exact_match_and_compose()
    {
        var (_, q) = NewPair(
            ("a", "kata", "plan", EntityStatus.InProgress, 1),
            ("b", "kata", "done", EntityStatus.Closed, 2),
            ("c", "triage", "plan", EntityStatus.InProgress, 3));

        var byType = await q.Query(Q(type: "kata"), CancellationToken.None);
        byType.Items.Select(e => e.Id).Should().BeEquivalentTo(new[] { "a", "b" });

        var byBoth = await q.Query(Q(type: "kata", state: "plan"), CancellationToken.None);
        byBoth.Items.Select(e => e.Id).Should().Equal("a");

        var byStatus = await q.Query(Q(status: EntityStatus.Closed), CancellationToken.None);
        byStatus.Items.Select(e => e.Id).Should().Equal("b");
    }

    [Fact]
    public async Task A_full_keyset_walk_equals_an_unpaged_read()
    {
        var (_, q) = NewPair(
            Enumerable.Range(0, 7)
                .Select(i => ($"e{i}", "t", "s", EntityStatus.InProgress, i))
                .ToArray());

        var unpaged = await q.Query(Q(limit: 50), CancellationToken.None);

        var walked = new List<string>();
        EntityKey? after = null;
        do
        {
            var page = await q.Query(Q(after: after, limit: 3), CancellationToken.None);
            walked.AddRange(page.Items.Select(e => e.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().Equal(unpaged.Items.Select(e => e.Id));
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Ties_on_the_sort_field_do_not_break_the_walk()
    {
        // Every entity shares one CreatedUtc to the tick. A single-field cursor passes the walk test
        // above and loses rows here; only the (CreatedUtc, Id) composite survives.
        var (_, q) = NewPair(
            ("a", "t", "s", EntityStatus.InProgress, 5),
            ("b", "t", "s", EntityStatus.InProgress, 5),
            ("c", "t", "s", EntityStatus.InProgress, 5),
            ("d", "t", "s", EntityStatus.InProgress, 5),
            ("e", "t", "s", EntityStatus.InProgress, 5));

        var walked = new List<string>();
        EntityKey? after = null;
        do
        {
            var page = await q.Query(Q(after: after, limit: 2), CancellationToken.None);
            walked.AddRange(page.Items.Select(e => e.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().HaveCount(5);
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Next_is_null_on_the_final_page()
    {
        var (_, q) = NewPair(("a", "t", "s", EntityStatus.InProgress, 1));

        var page = await q.Query(Q(limit: 50), CancellationToken.None);

        page.Items.Should().HaveCount(1);
        page.Next.Should().BeNull();
    }

    [Fact]
    public async Task Id_sort_is_ordinal()
    {
        // Ordinal is what COLLATE "C" and Mongo binary ordering both reduce to. Under a locale-aware
        // collation "A-b" sorts after "Ab"; under byte order it sorts before.
        var (_, q) = NewPair(
            ("A-b", "t", "s", EntityStatus.InProgress, 1),
            ("Ab", "t", "s", EntityStatus.InProgress, 2));

        var page = await q.Query(Q(sort: EntitySort.Id, order: SortOrder.Asc), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("A-b", "Ab");
    }
}
```

- [ ] **Step 2: Run and confirm it fails to compile**

```bash
dotnet build engine/tests/Shokunin.Statecharts.Tests -maxcpucount:1
```

Expected: FAIL — `IEntityQuery`, `EntityQuery`, `EntityKey`, `EntityPage`, `EntitySort`, `SortOrder`, and `InMemoryEntityQuery` do not exist.

- [ ] **Step 3: Write the port**

Create `engine/src/Shokunin.Statecharts/Runtime/IEntityQuery.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Runtime;

/// <summary>Which field a listing is ordered by. The tiebreak is ALWAYS Id, whichever is chosen.</summary>
public enum EntitySort
{
    CreatedUtc,
    Id
}

public enum SortOrder
{
    Asc,
    Desc
}

/// <summary>
/// One position in the total order a listing walks: the sort field's value plus the Id tiebreak.
/// Composite rather than single-field because entities created in the same tick are ordinary, and a
/// single-field cursor silently drops every tied row after the first when a tie spans a page boundary.
/// </summary>
public sealed record EntityKey(DateTime CreatedUtc, string Id);

/// <summary>
/// One page request. Filters are exact-match and compose with AND. After is the exclusive lower bound
/// in the requested order — null means the first page.
/// </summary>
public sealed record EntityQuery(
    string? EntityType,
    string? State,
    EntityStatus? Status,
    EntitySort Sort,
    SortOrder Order,
    EntityKey? After,
    int Limit);

/// <summary>One page of results. Next is null when this is the final page.</summary>
public sealed record EntityPage(IReadOnlyList<EntityInstance> Items, EntityKey? Next);

/// <summary>
/// Listing over the entity store. A SEPARATE port from IEntityStore rather than more methods on it,
/// and asynchronous where IEntityStore is synchronous.
/// </summary>
/// <remarks>
/// IEntityStore's synchrony is a decision, not an accident: it is called from inside workflow-core
/// step bodies during a synchronous, lock-held transition run (ADR-0022, ADR-0023), where blocking is
/// the point. This port has no such caller — its only caller is an HTTP handler, and both providers'
/// paging APIs are async-native. Making it synchronous would block a request thread on a paged scan
/// to buy symmetry with a constraint it does not share. Do not "fix" the inconsistency.
/// </remarks>
public interface IEntityQuery
{
    Task<EntityPage> Query(EntityQuery q, CancellationToken ct);
}
```

- [ ] **Step 4: Expose the in-memory store's contents**

Open `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityStore.cs` and add a snapshot accessor beside the existing members. Match whatever the backing field is actually named; the point is a stable, copied snapshot rather than a live reference:

```csharp
    /// <summary>A point-in-time snapshot of every stored entity, for InMemoryEntityQuery. Copied
    /// rather than exposed live so a caller enumerating a page cannot observe a concurrent write
    /// mid-enumeration.</summary>
    internal IReadOnlyList<EntityInstance> Snapshot()
    {
        lock (_gate)
        {
            return _entities.Values.Select(Clone).ToList();
        }
    }
```

If the class has no `_gate` lock and no `Clone` helper, reuse whatever serialization mechanism `Load` already uses and copy the same way `Load` returns a copy. Do not introduce a second locking idiom.

Add `[assembly: InternalsVisibleTo("Shokunin.Statecharts.Tests")]` only if the test project cannot already see internals; check for an existing `AssemblyInfo.cs` or `InternalsVisibleTo` in the csproj first, and if `InMemoryEntityQuery` needs it publicly, make `Snapshot()` public with the same doc comment instead.

- [ ] **Step 5: Write the in-memory query**

Create `engine/src/Shokunin.Statecharts/Runtime/InMemoryEntityQuery.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Statecharts.Runtime;

/// <summary>
/// IEntityQuery over InMemoryEntityStore. String ordering is ORDINAL, which is what COLLATE "C" on
/// Postgres and Mongo's binary string ordering both reduce to — so all three adapters agree on "in
/// order" by construction rather than by luck. Using the culture-sensitive default comparer here
/// would make this adapter the odd one out and break the keyset walk's provider parity.
/// </summary>
public sealed class InMemoryEntityQuery(InMemoryEntityStore store) : IEntityQuery
{
    public Task<EntityPage> Query(EntityQuery q, CancellationToken ct)
    {
        var filtered = store.Snapshot().Where(e =>
            (q.EntityType is null || e.EntityType == q.EntityType) &&
            (q.State is null || e.State == q.State) &&
            (q.Status is null || e.Status == q.Status));

        var ordered = Order(filtered, q).ToList();

        var afterIndex = q.After is null
            ? -1
            : ordered.FindIndex(e => e.CreatedUtc == q.After.CreatedUtc && e.Id == q.After.Id);

        var page = ordered.Skip(afterIndex + 1).Take(q.Limit + 1).ToList();

        // Limit + 1 is how "is there a next page" is answered without a second count query. The extra
        // row is fetched, used as the has-more signal, and discarded.
        var hasMore = page.Count > q.Limit;
        var items = hasMore ? page.Take(q.Limit).ToList() : page;
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return Task.FromResult(new EntityPage(items, next));
    }

    private static IEnumerable<EntityInstance> Order(IEnumerable<EntityInstance> source, EntityQuery q) =>
        (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => source
                .OrderByDescending(e => e.CreatedUtc)
                .ThenBy(e => e.Id, StringComparer.Ordinal),
            (EntitySort.CreatedUtc, SortOrder.Asc) => source
                .OrderBy(e => e.CreatedUtc)
                .ThenBy(e => e.Id, StringComparer.Ordinal),
            (EntitySort.Id, SortOrder.Desc) => source
                .OrderByDescending(e => e.Id, StringComparer.Ordinal),
            _ => source.OrderBy(e => e.Id, StringComparer.Ordinal),
        };
}
```

- [ ] **Step 6: Run the tests**

```bash
dotnet test engine/tests/Shokunin.Statecharts.Tests -maxcpucount:1 --filter "FullyQualifiedName~InMemoryEntityQueryTests"
```

Expected: PASS, all six facts.

- [ ] **Step 7: Mutation-check the tie fact**

Temporarily change `InMemoryEntityQuery`'s `next` computation to drop the `Id` tiebreak — `new EntityKey(items[^1].CreatedUtc, "")` — and the `afterIndex` lookup to match on `CreatedUtc` alone. Re-run.

Expected: `Ties_on_the_sort_field_do_not_break_the_walk` goes RED. If it stays green, the fact does not prove what it claims and must be strengthened before proceeding — this is exactly the failure mode ADR-0033 records for `A_replayed_command_is_applied_exactly_once`. Revert the mutation and confirm green again.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(statecharts): add the IEntityQuery port and its in-memory adapter

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 4: The shared contract suite and the EF implementation

**Files:**
- Create: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityQueryContractTests.cs`
- Create: `engine/src/Shokunin.Persistence.EntityFramework/EfEntityQuery.cs`
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresEntityQueryTests.cs`

**Interfaces:**
- Consumes: everything Task 3 produced.
- Produces: `EntityQueryContractTests` with `protected abstract (IEntityStore Store, IEntityQuery Query) NewPair();` — Task 5 subclasses it. `EfEntityQuery(StatechartDbContext db)`.

- [ ] **Step 1: Write the shared contract suite**

Create `engine/tests/Shokunin.Persistence.Contract.Tests/EntityQueryContractTests.cs`. It mirrors the in-memory facts, plus the provider-ordering fact that only means something against a real database:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Contract.Tests;

/// <summary>
/// The behavior every IEntityQuery implementation must satisfy, run against real backends
/// (ADR-0021's "one shared store contract test"). Mirrors InMemoryEntityQueryTests so all three
/// adapters are held to one contract.
/// </summary>
public abstract class EntityQueryContractTests
{
    protected abstract (IEntityStore Store, IEntityQuery Query) NewPair();

    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static void Seed(
        IEntityStore store,
        params (string Id, string Type, string State, EntityStatus Status, int MinutesOld)[] rows)
    {
        foreach (var r in rows)
        {
            store.Create(new EntityInstance
            {
                Id = r.Id,
                EntityType = r.Type,
                DefinitionId = "d",
                DefinitionVersion = 1,
                State = r.State,
                Status = r.Status,
                Data = new JObject(),
                Seq = 0,
                CreatedUtc = Base.AddMinutes(r.MinutesOld)
            });
        }
    }

    private static EntityQuery Q(
        string? type = null,
        string? state = null,
        EntityStatus? status = null,
        EntitySort sort = EntitySort.CreatedUtc,
        SortOrder order = SortOrder.Desc,
        EntityKey? after = null,
        int limit = 50) => new(type, state, status, sort, order, after, limit);

    private static async Task<List<string>> WalkAll(IEntityQuery q, int pageSize, EntityQuery template)
    {
        var walked = new List<string>();
        EntityKey? after = null;
        do
        {
            var page = await q.Query(template with { After = after, Limit = pageSize }, CancellationToken.None);
            walked.AddRange(page.Items.Select(e => e.Id));
            after = page.Next;
        }
        while (after is not null);

        return walked;
    }

    [Fact]
    public async Task Newest_first_is_the_default_order()
    {
        var (store, q) = NewPair();
        Seed(store,
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("b", "t", "s", EntityStatus.InProgress, 3),
            ("c", "t", "s", EntityStatus.InProgress, 2));

        var page = await q.Query(Q(), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("b", "c", "a");
    }

    [Fact]
    public async Task Filters_are_exact_match_and_compose()
    {
        var (store, q) = NewPair();
        Seed(store,
            ("a", "kata", "plan", EntityStatus.InProgress, 1),
            ("b", "kata", "done", EntityStatus.Closed, 2),
            ("c", "triage", "plan", EntityStatus.InProgress, 3));

        (await q.Query(Q(type: "kata"), CancellationToken.None))
            .Items.Select(e => e.Id).Should().BeEquivalentTo(new[] { "a", "b" });
        (await q.Query(Q(type: "kata", state: "plan"), CancellationToken.None))
            .Items.Select(e => e.Id).Should().Equal("a");
        (await q.Query(Q(status: EntityStatus.Closed), CancellationToken.None))
            .Items.Select(e => e.Id).Should().Equal("b");
    }

    [Fact]
    public async Task A_full_keyset_walk_equals_an_unpaged_read()
    {
        var (store, q) = NewPair();
        Seed(store, Enumerable.Range(0, 7)
            .Select(i => ($"e{i}", "t", "s", EntityStatus.InProgress, i))
            .ToArray());

        var unpaged = await q.Query(Q(limit: 50), CancellationToken.None);
        var walked = await WalkAll(q, 3, Q());

        walked.Should().Equal(unpaged.Items.Select(e => e.Id));
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Ties_on_the_sort_field_do_not_break_the_walk()
    {
        var (store, q) = NewPair();
        Seed(store,
            ("a", "t", "s", EntityStatus.InProgress, 5),
            ("b", "t", "s", EntityStatus.InProgress, 5),
            ("c", "t", "s", EntityStatus.InProgress, 5),
            ("d", "t", "s", EntityStatus.InProgress, 5),
            ("e", "t", "s", EntityStatus.InProgress, 5));

        var walked = await WalkAll(q, 2, Q());

        walked.Should().HaveCount(5);
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Id_ordering_is_byte_order_not_locale_order()
    {
        // Under a locale-aware Postgres collation "Ab" sorts BEFORE "A-b" (punctuation is ignored at
        // the primary level); under COLLATE "C" and under Mongo's binary ordering, "A-b" comes first
        // because '-' (0x2D) is below 'b' (0x62). This fact goes red the moment the column collation
        // is dropped, which is the whole reason it exists. Do not "simplify" it to plain ids.
        var (store, q) = NewPair();
        Seed(store,
            ("A-b", "t", "s", EntityStatus.InProgress, 1),
            ("Ab", "t", "s", EntityStatus.InProgress, 2),
            ("A_b", "t", "s", EntityStatus.InProgress, 3));

        var page = await q.Query(Q(sort: EntitySort.Id, order: SortOrder.Asc), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("A-b", "A_b", "Ab");
    }

    [Fact]
    public async Task Next_is_null_on_the_final_page()
    {
        var (store, q) = NewPair();
        Seed(store, ("a", "t", "s", EntityStatus.InProgress, 1));

        var page = await q.Query(Q(limit: 50), CancellationToken.None);

        page.Items.Should().HaveCount(1);
        page.Next.Should().BeNull();
    }
}
```

- [ ] **Step 2: Write the Postgres subclass**

Create `engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresEntityQueryTests.cs`, mirroring `PostgresEntityStoreTests` exactly:

```csharp
using System.Threading;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Runs the shared EntityQueryContractTests behavior suite against EfEntityQuery on a real Postgres
/// container. The store and the query share ONE DbContext deliberately: the suite seeds through the
/// store and reads through the query, and two contexts over the same database would let a seeded row
/// be invisible to the reader for reasons that have nothing to do with the behavior under test.
/// </summary>
public class PostgresEntityQueryTests : EntityQueryContractTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg;
    public PostgresEntityQueryTests(PostgresFixture pg) => _pg = pg;

    protected override (IEntityStore Store, IEntityQuery Query) NewPair()
    {
        var db = TestDb.NewStatechartDbContext(_pg.ConnectionString);
        new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return (new EfEntityStore(db, new NpgsqlUniqueViolationClassifier()), new EfEntityQuery(db));
    }
}
```

- [ ] **Step 3: Run and confirm it fails**

```bash
dotnet build engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1
```

Expected: FAIL — `EfEntityQuery` does not exist.

- [ ] **Step 4: Write the EF implementation**

Create `engine/src/Shokunin.Persistence.EntityFramework/EfEntityQuery.cs`:

```csharp
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// IEntityQuery over StatechartDbContext. Every filter, the keyset predicate, the ordering and the
/// limit are pushed into SQL — nothing is folded in application memory, which is the whole point of
/// the port existing separately from IEntityStore.
/// </summary>
/// <remarks>
/// The keyset predicate is written in expanded form (a < b OR (a = b AND c > d)) rather than as a
/// row-value comparison ((a, c) &lt; (b, d)), because EF Core 8 cannot translate row-value
/// comparison. The expanded form produces the same plan against the (CreatedUtc, Id) index.
/// Ordering by Id relies on the column's COLLATE "C" declaration in StatechartDbContext, which is
/// what makes this adapter agree with the Mongo and in-memory adapters about "in order".
/// </remarks>
public sealed class EfEntityQuery(StatechartDbContext db) : IEntityQuery
{
    public async Task<EntityPage> Query(EntityQuery q, CancellationToken ct)
    {
        var rows = db.Entities.AsNoTracking().AsQueryable();

        if (q.EntityType is not null) rows = rows.Where(r => r.EntityType == q.EntityType);
        if (q.State is not null) rows = rows.Where(r => r.State == q.State);
        if (q.Status is not null) rows = rows.Where(r => r.Status == q.Status);

        rows = ApplyKeyset(rows, q);
        rows = ApplyOrder(rows, q);

        // Limit + 1 answers "is there a next page" without a second count query. The extra row is
        // fetched, used as the has-more signal, and discarded.
        var page = await rows.Take(q.Limit + 1).ToListAsync(ct);

        var hasMore = page.Count > q.Limit;
        var items = (hasMore ? page.Take(q.Limit) : page).Select(ToInstance).ToList();
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return new EntityPage(items, next);
    }

    private static IQueryable<EntityRow> ApplyKeyset(IQueryable<EntityRow> rows, EntityQuery q)
    {
        if (q.After is null) return rows;

        var c = q.After.CreatedUtc;
        var i = q.After.Id;

        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => rows.Where(
                r => r.CreatedUtc < c || (r.CreatedUtc == c && string.Compare(r.Id, i) > 0)),
            (EntitySort.CreatedUtc, SortOrder.Asc) => rows.Where(
                r => r.CreatedUtc > c || (r.CreatedUtc == c && string.Compare(r.Id, i) > 0)),
            (EntitySort.Id, SortOrder.Desc) => rows.Where(r => string.Compare(r.Id, i) < 0),
            _ => rows.Where(r => string.Compare(r.Id, i) > 0),
        };
    }

    private static IQueryable<EntityRow> ApplyOrder(IQueryable<EntityRow> rows, EntityQuery q) =>
        (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => rows.OrderByDescending(r => r.CreatedUtc).ThenBy(r => r.Id),
            (EntitySort.CreatedUtc, SortOrder.Asc) => rows.OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id),
            (EntitySort.Id, SortOrder.Desc) => rows.OrderByDescending(r => r.Id),
            _ => rows.OrderBy(r => r.Id),
        };

    private static EntityInstance ToInstance(EntityRow r) => new()
    {
        Id = r.Id,
        EntityType = r.EntityType,
        DefinitionId = r.DefinitionId,
        DefinitionVersion = r.DefinitionVersion,
        State = r.State,
        Status = r.Status,
        Data = r.Data,
        Seq = r.Seq,
        ClosedAt = r.ClosedAt,
        CreatedUtc = r.CreatedUtc
    };
}
```

Note the deliberate asymmetry in the `CreatedUtc` keyset arms: the `Id` tiebreak is always `> i`, in both `Asc` and `Desc`, because the tiebreak within an equal-`CreatedUtc` group is always ascending — see `ApplyOrder`, where `ThenBy` is ascending in both arms.

- [ ] **Step 5: Run the Postgres suite**

```bash
docker compose up -d
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1 --filter "FullyQualifiedName~PostgresEntityQueryTests"
```

Expected: PASS, all six facts. If `Id_ordering_is_byte_order_not_locale_order` fails, Task 2's collation did not reach the database — do not weaken the fact, fix the migration.

- [ ] **Step 6: Mutation-check the collation fact**

Temporarily remove `.UseCollation("C")` from `EntityRow.Id` in `StatechartDbContext`, generate and apply a migration reverting it, and re-run.

Expected: `Id_ordering_is_byte_order_not_locale_order` goes RED. Revert both the model change and the throwaway migration, confirm green.

- [ ] **Step 7: Commit**

```bash
git add -A
git commit -m "feat(persistence): add the EF entity query adapter and its contract suite

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 5: The Mongo implementation

**Files:**
- Create: `engine/src/Shokunin.Persistence.Mongo/MongoEntityQuery.cs`
- Create: `engine/tests/Shokunin.Persistence.Mongo.Tests/MongoEntityQueryTests.cs`

**Interfaces:**
- Consumes: `EntityQueryContractTests` from Task 4, `EntityDocument.CreatedUtc` from Task 1.
- Produces: `MongoEntityQuery(IMongoDatabase database)`.

- [ ] **Step 1: Write the Mongo subclass**

Create `engine/tests/Shokunin.Persistence.Mongo.Tests/MongoEntityQueryTests.cs`, mirroring `MongoEntityStoreTests`:

```csharp
using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Mongo.Tests;

/// <summary>
/// Runs the shared EntityQueryContractTests behavior suite against MongoEntityQuery on a real
/// ephemeral Mongo instance. Each NewPair call gets its own uniquely-named database on the shared
/// mongod, so facts never see another test's documents.
/// </summary>
public class MongoEntityQueryTests : EntityQueryContractTests, IClassFixture<MongoFixture>
{
    private readonly MongoFixture _mongo;

    public MongoEntityQueryTests(MongoFixture mongo) => _mongo = mongo;

    protected override (IEntityStore Store, IEntityQuery Query) NewPair()
    {
        var client = new MongoClient(_mongo.ConnectionString);
        var database = client.GetDatabase($"shokunin_entity_query_{Guid.NewGuid():N}");
        new MongoStatechartSchemaInitializer(database).Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return (new MongoEntityStore(database), new MongoEntityQuery(database));
    }
}
```

- [ ] **Step 2: Run and confirm it fails**

```bash
dotnet build engine/tests/Shokunin.Persistence.Mongo.Tests -maxcpucount:1
```

Expected: FAIL — `MongoEntityQuery` does not exist.

- [ ] **Step 3: Write the Mongo implementation**

Create `engine/src/Shokunin.Persistence.Mongo/MongoEntityQuery.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// IEntityQuery over the entities collection. Filters, keyset, sort and limit all run server-side.
/// </summary>
/// <remarks>
/// Mongo compares strings by binary byte order, which is what COLLATE "C" gives on Postgres and what
/// StringComparer.Ordinal gives in memory — so no collation is configured here on purpose. Setting a
/// collation on this collection or on these queries would make Mongo the outlier and break the
/// keyset walk's provider parity.
/// </remarks>
public sealed class MongoEntityQuery(IMongoDatabase database) : IEntityQuery
{
    private readonly IMongoCollection<EntityDocument> _collection =
        database.GetCollection<EntityDocument>("entities");

    public async Task<EntityPage> Query(EntityQuery q, CancellationToken ct)
    {
        var b = Builders<EntityDocument>.Filter;
        var filter = b.Empty;

        if (q.EntityType is not null) filter &= b.Eq(d => d.EntityType, q.EntityType);
        if (q.State is not null) filter &= b.Eq(d => d.State, q.State);
        if (q.Status is not null) filter &= b.Eq(d => d.Status, q.Status.Value);

        if (q.After is not null) filter &= Keyset(b, q);

        var sort = Sort(q);

        // Limit + 1 answers "is there a next page" without a second count query.
        var documents = await _collection
            .Find(filter)
            .Sort(sort)
            .Limit(q.Limit + 1)
            .ToListAsync(ct);

        var hasMore = documents.Count > q.Limit;
        var items = (hasMore ? documents.Take(q.Limit) : documents).Select(ToInstance).ToList();
        var next = hasMore && items.Count > 0
            ? new EntityKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return new EntityPage(items, next);
    }

    private static FilterDefinition<EntityDocument> Keyset(
        FilterDefinitionBuilder<EntityDocument> b, EntityQuery q)
    {
        var c = q.After!.CreatedUtc;
        var i = q.After.Id;

        // Expanded rather than a row-value comparison, matching EfEntityQuery's shape so the two
        // adapters are readable side by side. The Id tiebreak is ascending in BOTH CreatedUtc
        // directions, because ties are always broken ascending — see Sort below.
        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) => b.Or(
                b.Lt(d => d.CreatedUtc, c),
                b.And(b.Eq(d => d.CreatedUtc, c), b.Gt(d => d.EntityId, i))),
            (EntitySort.CreatedUtc, SortOrder.Asc) => b.Or(
                b.Gt(d => d.CreatedUtc, c),
                b.And(b.Eq(d => d.CreatedUtc, c), b.Gt(d => d.EntityId, i))),
            (EntitySort.Id, SortOrder.Desc) => b.Lt(d => d.EntityId, i),
            _ => b.Gt(d => d.EntityId, i),
        };
    }

    private static SortDefinition<EntityDocument> Sort(EntityQuery q)
    {
        var s = Builders<EntityDocument>.Sort;
        return (q.Sort, q.Order) switch
        {
            (EntitySort.CreatedUtc, SortOrder.Desc) =>
                s.Descending(d => d.CreatedUtc).Ascending(d => d.EntityId),
            (EntitySort.CreatedUtc, SortOrder.Asc) =>
                s.Ascending(d => d.CreatedUtc).Ascending(d => d.EntityId),
            (EntitySort.Id, SortOrder.Desc) => s.Descending(d => d.EntityId),
            _ => s.Ascending(d => d.EntityId),
        };
    }

    private static EntityInstance ToInstance(EntityDocument d) => new()
    {
        Id = d.EntityId,
        EntityType = d.EntityType,
        DefinitionId = d.DefinitionId,
        DefinitionVersion = d.DefinitionVersion,
        State = d.State,
        Status = d.Status,
        Data = d.Data,
        Seq = d.Seq,
        ClosedAt = d.ClosedAt,
        CreatedUtc = d.CreatedUtc
    };
}
```

- [ ] **Step 4: Run the Mongo suite**

```bash
dotnet test engine/tests/Shokunin.Persistence.Mongo.Tests -maxcpucount:1 --filter "FullyQualifiedName~MongoEntityQueryTests"
```

Expected: PASS, all six facts.

If `Create_then_load_round_trips_created_utc`-style precision bites here, remember BSON UTC datetime is millisecond-resolution — the contract facts seed on whole minutes precisely so that precision never enters into ordering.

- [ ] **Step 5: Run all three adapters together**

```bash
dotnet test engine/tests/Shokunin.Statecharts.Tests -maxcpucount:1
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1
dotnet test engine/tests/Shokunin.Persistence.Mongo.Tests -maxcpucount:1
```

Expected: PASS. This is the point at which "one shared contract, three adapters" is actually true.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "feat(persistence): add the Mongo entity query adapter

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 6: The opaque cursor codec

**Files:**
- Create: `service/src/Shokunin.Web/Cursor.cs`
- Create: `service/tests/Shokunin.IntegrationTests/CursorCodecTests.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks — deliberately independent of the port, so it is testable with no database.
- Produces: `Cursor.Encode(string fingerprint, params string[] key) -> string` and `Cursor.Decode(string cursor, string fingerprint) -> Result<string[]>`. Tasks 7 and 9 both use these.

- [ ] **Step 1: Write the failing tests**

Create `service/tests/Shokunin.IntegrationTests/CursorCodecTests.cs`:

```csharp
using FluentAssertions;
using Shokunin.SharedKernel;
using Shokunin.Web;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The wire cursor's own facts. No database and no endpoint: the codec is a transport concern the
/// stores never see, so it is proven here in isolation and used by both list endpoints.
/// </summary>
public class CursorCodecTests
{
    [Fact]
    public void A_cursor_round_trips_its_key()
    {
        var cursor = Cursor.Encode("fp", "2026-01-01T00:00:00.0000000Z", "abc");

        var decoded = Cursor.Decode(cursor, "fp");

        decoded.IsSuccess.Should().BeTrue();
        decoded.Value.Should().Equal("2026-01-01T00:00:00.0000000Z", "abc");
    }

    [Fact]
    public void A_cursor_minted_under_one_filter_set_is_rejected_against_another()
    {
        // The fingerprint is what stops a client pasting a cursor from one filtered listing into a
        // differently filtered one and silently receiving a page with gaps in it.
        var cursor = Cursor.Encode("filters=type:kata", "2026-01-01T00:00:00.0000000Z", "abc");

        var decoded = Cursor.Decode(cursor, "filters=type:triage");

        decoded.IsSuccess.Should().BeFalse();
        decoded.Error!.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void A_malformed_cursor_is_a_validation_error_not_an_exception()
    {
        Cursor.Decode("not-base64-at-all!!", "fp").IsSuccess.Should().BeFalse();
        Cursor.Decode("", "fp").IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void A_cursor_from_a_future_format_version_is_rejected()
    {
        // The version byte exists so a later format change fails loudly on an old client's cursor
        // instead of being misread as a key.
        var forged = System.Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("""{"v":2,"k":["x"],"f":"fp"}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Cursor.Decode(forged, "fp").IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Encoding_is_url_safe()
    {
        // Cursors travel in a query string. '+' and '/' from standard base64 would need escaping and
        // are a classic source of "works in curl, breaks in the browser" bugs.
        var cursor = Cursor.Encode("fp", "ÿþý payload with spaces", "id/with/slashes");

        cursor.Should().NotContain("+").And.NotContain("/").And.NotContain("=");
    }
}
```

Confirm the exact spelling of `Result`'s success and error members before running — read `service/src/Shokunin.SharedKernel/Result.cs` and adjust `IsSuccess` / `Value` / `Error!.Kind` / `ErrorKind.Validation` to whatever that type actually exposes. Do not add members to `Result` for this test.

- [ ] **Step 2: Run and confirm it fails**

```bash
dotnet build service/tests/Shokunin.IntegrationTests -maxcpucount:1
```

Expected: FAIL — `Cursor` does not exist.

- [ ] **Step 3: Write the codec**

Create `service/src/Shokunin.Web/Cursor.cs`:

```csharp
using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Shokunin.SharedKernel;

namespace Shokunin.Web;

/// <summary>
/// The opaque wire form of a keyset position. Lives at TRANSPORT, not in a persistence port: the
/// stores speak typed keyset positions and never see a cursor string.
/// </summary>
/// <remarks>
/// <para>
/// This placement is why no shared paging library exists. The engine cannot reference
/// Shokunin.SharedKernel (ADR-0001 keeps service concerns out of the engine), so a codec used by both
/// the engine's adapters and a service module would need a new project beneath both. Putting the wire
/// format where the wire is removes the need entirely.
/// </para>
/// <para>
/// The fingerprint is a caller-computed string identifying the filter set, sort field and direction a
/// cursor was minted under. Decode refuses a cursor whose fingerprint disagrees, which is what stops a
/// client from paginating a cursor into a different filter set and silently receiving pages with gaps.
/// </para>
/// </remarks>
public static class Cursor
{
    private const int Version = 1;

    public static string Encode(string fingerprint, params string[] key)
    {
        var json = JsonSerializer.Serialize(new Envelope(Version, key, fingerprint));
        return ToUrlSafe(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)));
    }

    public static Result<string[]> Decode(string? cursor, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(cursor))
            return Error.Validation("cursor is empty.");

        Envelope? envelope;
        try
        {
            var bytes = Convert.FromBase64String(FromUrlSafe(cursor));
            envelope = JsonSerializer.Deserialize<Envelope>(Encoding.UTF8.GetString(bytes));
        }
        catch (Exception e) when (e is FormatException or JsonException or DecoderFallbackException)
        {
            // A malformed cursor is a bad REQUEST, never a 500. Caught narrowly by the three types
            // this decode path can actually produce rather than by a bare catch.
            return Error.Validation("cursor is malformed.");
        }

        if (envelope is null)
            return Error.Validation("cursor is malformed.");

        if (envelope.V != Version)
            return Error.Validation("cursor was minted by an incompatible version and cannot be read.");

        if (envelope.F != fingerprint)
            return Error.Validation(
                "cursor was minted for a different filter, sort, or order and cannot be continued here.");

        return envelope.K ?? Array.Empty<string>();
    }

    private static string ToUrlSafe(string base64) =>
        base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string FromUrlSafe(string urlSafe)
    {
        var s = urlSafe.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '=');
    }

    private sealed record Envelope(int V, string[] K, string F);
}
```

- [ ] **Step 4: Run the tests**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~CursorCodecTests"
```

Expected: PASS, all five facts.

- [ ] **Step 5: Mutation-check the fingerprint fact**

Temporarily delete the `envelope.F != fingerprint` check. Re-run.

Expected: `A_cursor_minted_under_one_filter_set_is_rejected_against_another` goes RED. Restore, confirm green.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "feat(web): add the opaque keyset cursor codec

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 7: `GET /v1/entities`

Read `docs/adr/0027-request-pipeline.md` and `.claude/skills/create-endpoint` before starting. `SK0001` and `SK0003` are build errors, not conventions.

**Files:**
- Modify: `service/src/Shokunin.Modules.Entities/Transport/EntityContracts.cs`
- Create: `service/src/Shokunin.Modules.Entities/Domain/EntityLister.cs`
- Create: `service/src/Shokunin.Modules.Entities/Transport/ListEntitiesEndpoint.cs`
- Modify: wherever `EntityReader` is registered in DI (find it with `grep -rn "EntityReader" service/src --include=*.cs`)
- Modify: wherever the host registers `IEntityStore` (add `IEntityQuery` alongside, in `HostComposition`)
- Create: `service/tests/Shokunin.IntegrationTests/ListEntitiesTests.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/OpenApiDocumentTests.cs`

**Interfaces:**
- Consumes: `IEntityQuery` (Task 3), `Cursor` (Task 6).
- Produces: `GET /v1/entities` returning `ListEntitiesResponse { EntitySummaryResponse[] Items, string? NextCursor }`.

- [ ] **Step 1: Write the failing integration tests**

Create `service/tests/Shokunin.IntegrationTests/ListEntitiesTests.cs`. Model the fixture setup on the existing `CommandIntakeTests` in the same project — read it first and reuse its factory, its definition-publishing helper, and its entity-creation helper rather than inventing new ones:

```csharp
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// GET /v1/entities over the real HTTP surface. The cross-provider paging behavior is proven at the
/// port by EntityQueryContractTests; these facts prove the TRANSPORT contract on top of it — the
/// cursor round-trip, the filter fingerprint, and the limit guard.
/// </summary>
public class ListEntitiesTests(SkeletonAppFactory factory) : IClassFixture<SkeletonAppFactory>
{
    private sealed record Page(List<Item> Items, string? NextCursor);
    private sealed record Item(string Id, string EntityType, string State, string Status);

    [Fact]
    public async Task A_full_keyset_walk_over_http_returns_every_entity_exactly_once()
    {
        var client = factory.CreateClient();
        var ids = await SeedEntities(client, count: 7);

        var walked = new List<string>();
        string? cursor = null;
        do
        {
            var url = cursor is null ? "/v1/entities?limit=3" : $"/v1/entities?limit=3&cursor={cursor}";
            var page = await client.GetFromJsonAsync<Page>(url);
            page.Should().NotBeNull();
            walked.AddRange(page!.Items.Select(i => i.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        walked.Should().OnlyHaveUniqueItems();
        walked.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task A_cursor_cannot_be_carried_into_a_different_filter()
    {
        var client = factory.CreateClient();
        await SeedEntities(client, count: 4);

        var first = await client.GetFromJsonAsync<Page>("/v1/entities?limit=2");
        first!.NextCursor.Should().NotBeNull();

        var response = await client.GetAsync($"/v1/entities?limit=2&type=something-else&cursor={first.NextCursor}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_limit_above_the_maximum_is_rejected_rather_than_clamped()
    {
        // Rejected, not clamped: a silent clamp is how a client convinces itself it read the whole set.
        var response = await factory.CreateClient().GetAsync("/v1/entities?limit=1000");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_listing_does_not_carry_entity_data()
    {
        // Data is unbounded and would dominate a page, exactly as DefinitionSummary drops Text. It is
        // also JsonElement?, which generates as "void | null" in the TypeScript client.
        var client = factory.CreateClient();
        await SeedEntities(client, count: 1);

        var raw = await client.GetStringAsync("/v1/entities?limit=1");

        raw.Should().NotContain("\"data\"");
    }

    private static async Task<List<string>> SeedEntities(System.Net.Http.HttpClient client, int count)
    {
        // Reuse whatever CommandIntakeTests already does to publish a statechart definition and POST
        // /v1/entities. Return the created ids. Do NOT write directly to the store: these facts are
        // about the HTTP surface, and seeding underneath it would let a transport defect pass.
        throw new System.NotImplementedException("Replace with the helper from CommandIntakeTests.");
    }
}
```

Replace `SeedEntities` with the real helper before running — the `NotImplementedException` is there so an unfinished fixture fails loudly rather than passing vacuously.

- [ ] **Step 2: Add the transport contracts**

In `service/src/Shokunin.Modules.Entities/Transport/EntityContracts.cs`, after `EntityResponse`:

```csharp
/// <summary>
/// One row of a listing. Deliberately NOT EntityResponse: it drops Data, which is unbounded and would
/// dominate a page (exactly as DefinitionSummary drops Text), and which is JsonElement? — the known
/// codegen trap that generates as "void | null" in the TypeScript client. The point read keeps Data
/// and keeps that generated type; a listing has no reason to inherit it.
/// </summary>
public sealed class EntitySummaryResponse
{
    public string Id { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string DefinitionId { get; set; } = "";
    public int DefinitionVersion { get; set; }
    public string State { get; set; } = "";
    public string Status { get; set; } = "";
    public long Seq { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public static EntitySummaryResponse From(EntityInstance e) => new()
    {
        Id = e.Id,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status.ToString(),
        Seq = e.Seq,
        CreatedUtc = e.CreatedUtc,
        ClosedAt = e.ClosedAt,
    };
}

public sealed class ListEntitiesRequest
{
    public string? Type { get; set; }
    public string? State { get; set; }
    public string? Status { get; set; }
    public string? Sort { get; set; }
    public string? Order { get; set; }
    public string? Cursor { get; set; }
    public int? Limit { get; set; }
}

public sealed class ListEntitiesResponse
{
    public EntitySummaryResponse[] Items { get; set; } = [];
    public string? NextCursor { get; set; }
}
```

`ListEntitiesRequest` has seven public properties, so it does not hit `FastEndpoints.Swagger`'s parameterless-GET `NotSupportedException`.

- [ ] **Step 3: Write the domain lister**

Create `service/src/Shokunin.Modules.Entities/Domain/EntityLister.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Modules.Entities.Domain;

/// <summary>
/// Listing over the engine's entity query port, with parsing and bounds modeled as Errors. Sits
/// beside EntityReader for the same reason EntityReader exists: the endpoint stays a translation
/// layer and the decisions live where they can be tested without HTTP.
/// </summary>
public sealed class EntityLister(IEntityQuery entities)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public Result<EntityQuery> BuildQuery(
        string? type, string? state, string? status, string? sort, string? order, EntityKey? after, int? limit)
    {
        EntityStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<EntityStatus>(status, ignoreCase: true, out var s))
                return Error.Validation($"unknown status '{status}'.");
            parsedStatus = s;
        }

        var parsedSort = EntitySort.CreatedUtc;
        if (!string.IsNullOrWhiteSpace(sort) && !Enum.TryParse(sort, ignoreCase: true, out parsedSort))
            return Error.Validation($"unknown sort '{sort}'; expected 'createdUtc' or 'id'.");

        // The default direction depends on the field: newest-first is what a caller means by
        // "createdUtc", and a-to-z is what they mean by "id".
        var parsedOrder = parsedSort == EntitySort.CreatedUtc ? SortOrder.Desc : SortOrder.Asc;
        if (!string.IsNullOrWhiteSpace(order) && !Enum.TryParse(order, ignoreCase: true, out parsedOrder))
            return Error.Validation($"unknown order '{order}'; expected 'asc' or 'desc'.");

        var parsedLimit = limit ?? DefaultLimit;
        if (parsedLimit < 1 || parsedLimit > MaxLimit)
            return Error.Validation($"limit must be between 1 and {MaxLimit}.");

        return new EntityQuery(
            string.IsNullOrWhiteSpace(type) ? null : type,
            string.IsNullOrWhiteSpace(state) ? null : state,
            parsedStatus,
            parsedSort,
            parsedOrder,
            after,
            parsedLimit);
    }

    public Task<EntityPage> List(EntityQuery q, CancellationToken ct) => entities.Query(q, ct);
}
```

- [ ] **Step 4: Write the endpoint**

Create `service/src/Shokunin.Modules.Entities/Transport/ListEntitiesEndpoint.cs`:

```csharp
using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.Web;

namespace Shokunin.Modules.Entities.Transport;

internal sealed class ListEntitiesEndpoint(EntityLister lister)
    : ResultEndpoint<ListEntitiesRequest, ListEntitiesResponse>
{
    public override void Configure()
    {
        Get("/v1/entities");
        AllowAnonymous();
        // Declared explicitly rather than inferred: FastEndpoints infers a status from the response
        // type, which is how CreateEntityEndpoint shipped documented as 200 while returning 201.
        Description(b => b.Produces<ListEntitiesResponse>(200));
    }

    public override async Task HandleAsync(ListEntitiesRequest req, CancellationToken ct)
    {
        var fingerprint = Fingerprint(req);

        EntityKey? after = null;
        if (!string.IsNullOrWhiteSpace(req.Cursor))
        {
            var decoded = Cursor.Decode(req.Cursor, fingerprint);
            if (!decoded.IsSuccess)
            {
                await SendResultAsync(Result<ListEntitiesResponse>.Failure(decoded.Error!), r => r, ct);
                return;
            }

            var parts = decoded.Value!;
            if (parts.Length != 2
                || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture,
                       DateTimeStyles.RoundtripKind, out var createdUtc))
            {
                await SendResultAsync(
                    Result<ListEntitiesResponse>.Failure(Error.Validation("cursor is malformed.")), r => r, ct);
                return;
            }

            after = new EntityKey(createdUtc, parts[1]);
        }

        var query = lister.BuildQuery(req.Type, req.State, req.Status, req.Sort, req.Order, after, req.Limit);
        if (!query.IsSuccess)
        {
            await SendResultAsync(Result<ListEntitiesResponse>.Failure(query.Error!), r => r, ct);
            return;
        }

        var page = await lister.List(query.Value!, ct);

        Result<ListEntitiesResponse> result = new ListEntitiesResponse
        {
            Items = page.Items.Select(EntitySummaryResponse.From).ToArray(),
            NextCursor = page.Next is null
                ? null
                : Cursor.Encode(
                    fingerprint,
                    page.Next.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                    page.Next.Id),
        };

        await SendResultAsync(result, r => r, ct);
    }

    /// <summary>
    /// Identifies the filter set, sort field and direction a cursor was minted under. The LIMIT is
    /// deliberately excluded: changing page size mid-walk is legitimate and does not move the cursor's
    /// position in the order, where changing a filter or the sort does.
    /// </summary>
    private static string Fingerprint(ListEntitiesRequest r) =>
        string.Join('|', r.Type ?? "", r.State ?? "", r.Status ?? "", r.Sort ?? "", r.Order ?? "");
}
```

- [ ] **Step 5: Register `IEntityQuery` and `EntityLister`**

Find the existing registrations and add alongside them, one per provider branch:

```bash
grep -rn "EntityReader" service/src --include=*.cs
grep -rn "IEntityStore" service/src/Shokunin.Host --include=*.cs
```

Register `EfEntityQuery` as `IEntityQuery` on the Postgres branch of `HostComposition.AddPersistence` and `MongoEntityQuery` on the Mongo branch, exactly beside where `EfEntityStore` and `MongoEntityStore` are registered. Register `EntityLister` wherever `EntityReader` is registered.

- [ ] **Step 6: Add the OpenAPI status fact**

In `service/tests/Shokunin.IntegrationTests/OpenApiDocumentTests.cs`, add a fact pinning `GET /v1/entities` to a declared `200`, following the shape of the facts already there.

- [ ] **Step 7: Run the tests**

```bash
docker compose up -d
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~ListEntitiesTests|FullyQualifiedName~OpenApiDocumentTests"
```

Expected: PASS.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(entities): list entities with keyset paging and filters

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 8: Rewrite the catalog's latest-per-id query without changing its behavior

This task adds NO new behavior. Its whole value is that the existing `DefinitionStoreContractTests` stay green across the rewrite, proving it behavior-preserving before Task 9 lands new behavior on top. Do not fold Task 9 into it.

**Files:**
- Modify: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/PgDefinitionStore.cs` (the `List` method, around lines 107-127)
- Modify: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDefinitionStore.cs` (the `List` method, around lines 99-127)

**Interfaces:**
- Consumes: nothing new. `IDefinitionStore.List` keeps its current signature through this task.
- Produces: the same `IReadOnlyList<DefinitionSummary>`, computed in the database.

- [ ] **Step 1: Run the existing suite and record that it is green**

```bash
docker compose up -d
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~DefinitionStoreContractTests"
```

Expected: PASS. This is the baseline the rewrite must preserve. If it is not green before you start, stop and find out why.

- [ ] **Step 2: Rewrite the Postgres query**

Replace the body of `PgDefinitionStore.List` with the shape the probe verified (`docs/superpowers/plans/reports/2026-08-25-ef8-group-max-probe.md`):

```csharp
    public async Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct)
    {
        var kind = query.Kind?.ToString();
        var active = DefinitionStatus.Active.ToString();

        // Latest version per id, computed in the database. DISTINCT ON has no LINQ shape on EF Core 8,
        // but a group-max join does translate -- to ONE statement with the GROUP BY, the ordering and
        // the limit all pushed down (see the probe report for the generated SQL). Raw SQL was the
        // alternative and was rejected: it is invisible to EfModelDriftGate and to every compile-time
        // check in this repository.
        //
        // The filters live INSIDE the grouped subquery, which preserves the previous semantic exactly:
        // includeDeprecated=false yields the latest ACTIVE version even when a newer deprecated one
        // exists. The outer side is deliberately unfiltered -- (Id, Version) is the primary key, so the
        // join admits exactly the row the subquery already qualified, and repeating the predicates
        // outside would be redundant noise in the plan.
        var heads =
            from x in db.Definitions.AsNoTracking()
            where (kind == null || x.Kind == kind) && (query.IncludeDeprecated || x.Status == active)
            group x by x.Id into g
            select new { Id = g.Key, V = g.Max(x => x.Version) };

        var rows = await (
            from r in db.Definitions.AsNoTracking()
            join m in heads on new { r.Id, V = r.Version } equals new { m.Id, m.V }
            orderby r.Id
            select r).ToListAsync(ct);

        return rows.Select(ToSummary).ToList();
    }
```

The `orderby r.Id` now runs in the database against the `C`-collated column from Task 2, which is what keeps it byte-ordered and therefore identical to the `StringComparer.Ordinal` sort it replaces.

- [ ] **Step 3: Rewrite the Mongo query**

Replace the body of `MongoDefinitionStore.List`:

```csharp
    public async Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct)
    {
        var builder = Builders<DefinitionDocument>.Filter;
        var filter = builder.Empty;

        if (query.Kind is not null)
        {
            filter &= builder.Eq(d => d.Kind, query.Kind.Value.ToString());
        }

        if (!query.IncludeDeprecated)
        {
            filter &= builder.Eq(d => d.Status, DefinitionStatus.Active.ToString());
        }

        // Latest version per id, computed server-side, matching PgDefinitionStore's group-max join.
        // The second sort is load-bearing rather than redundant: $group does not preserve input order,
        // so the ordering the caller sees must be re-established after the grouping.
        var documents = await _collection.Aggregate()
            .Match(filter)
            .SortBy(d => d.DefinitionId).ThenByDescending(d => d.Version)
            .Group(d => d.DefinitionId, g => new { Id = g.Key, Doc = g.First() })
            .ReplaceRoot(x => x.Doc)
            .SortBy(d => d.DefinitionId)
            .ToListAsync(ct);

        return documents.Select(ToSummary).ToList();
    }
```

- [ ] **Step 4: Run the existing suite again**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~DefinitionStoreContractTests"
```

Expected: PASS, identically to Step 1. A failure here is a genuine behavior change introduced by the rewrite and must be fixed rather than accommodated by editing the test.

- [ ] **Step 5: Run the whole service suite**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1
```

Expected: PASS. `ListDefinitionsEndpoint`'s own facts exercise the rewritten path end to end.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "refactor(definitions): compute latest-per-id in the database

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 9: Paging, sort, and name filtering on the catalog

**Files:**
- Modify: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionRecords.cs`
- Modify: `service/src/Shokunin.Modules.Definitions/Domain/IDefinitionStore.cs`
- Modify: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/PgDefinitionStore.cs`
- Modify: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDefinitionStore.cs`
- Modify: `service/src/Shokunin.Modules.Definitions/Transport/ListDefinitionsEndpoint.cs` and its request/response contracts
- Modify: `service/tests/Shokunin.IntegrationTests/Fakes/FakeDefinitionStore.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/DefinitionStoreContractTests.cs`

**Interfaces:**
- Consumes: `Cursor` (Task 6), the rewritten queries (Task 8).
- Produces: `DefinitionKey(DateTime CreatedUtc, string Id)`, `DefinitionPage(IReadOnlyList<DefinitionSummary> Items, DefinitionKey? Next)`, `DefinitionSort { CreatedUtc, Id }`, and `DefinitionQuery(DefinitionKind? Kind, bool IncludeDeprecated, string? Name, DefinitionSort Sort, SortOrder Order, DefinitionKey? After, int Limit)`. `IDefinitionStore.List` returns `Task<DefinitionPage>`.

- [ ] **Step 1: Write the failing contract facts**

Add to `service/tests/Shokunin.IntegrationTests/DefinitionStoreContractTests.cs`, matching whatever seeding helper that file already uses:

```csharp
    [Fact]
    public async Task A_full_keyset_walk_equals_an_unpaged_read()
    {
        var store = NewStore();
        foreach (var id in new[] { "a", "b", "c", "d", "e", "f", "g" })
            await Publish(store, id);

        var unpaged = await store.List(Query(limit: 50), CancellationToken.None);

        var walked = new List<string>();
        DefinitionKey? after = null;
        do
        {
            var page = await store.List(Query(after: after, limit: 3), CancellationToken.None);
            walked.AddRange(page.Items.Select(s => s.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().Equal(unpaged.Items.Select(s => s.Id));
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task The_name_filter_matches_a_substring_case_insensitively()
    {
        var store = NewStore();
        await Publish(store, "kata-launch");
        await Publish(store, "TRIAGE-KATA");
        await Publish(store, "unrelated");

        var page = await store.List(Query(name: "kata"), CancellationToken.None);

        page.Items.Select(s => s.Id).Should().BeEquivalentTo(new[] { "kata-launch", "TRIAGE-KATA" });
    }

    [Fact]
    public async Task A_wildcard_in_the_name_filter_is_matched_literally()
    {
        // Unescaped, a '%' turns a Postgres LIKE into match-anything and quietly returns the whole
        // catalog. This fact goes red the moment the escaping is dropped.
        var store = NewStore();
        await Publish(store, "alpha");
        await Publish(store, "beta");

        var page = await store.List(Query(name: "%"), CancellationToken.None);

        page.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Id_sort_is_byte_order_on_every_provider()
    {
        var store = NewStore();
        await Publish(store, "A-b");
        await Publish(store, "Ab");
        await Publish(store, "A_b");

        var page = await store.List(
            Query(sort: DefinitionSort.Id, order: SortOrder.Asc), CancellationToken.None);

        page.Items.Select(s => s.Id).Should().Equal("A-b", "A_b", "Ab");
    }
```

Add the `Query(...)` helper to the same file, defaulting to the endpoint's defaults:

```csharp
    private static DefinitionQuery Query(
        DefinitionKind? kind = null,
        bool includeDeprecated = false,
        string? name = null,
        DefinitionSort sort = DefinitionSort.CreatedUtc,
        SortOrder order = SortOrder.Desc,
        DefinitionKey? after = null,
        int limit = 50) => new(kind, includeDeprecated, name, sort, order, after, limit);
```

`Publish(store, id)` should reuse whatever the file already does to publish a draft; if it has no such helper, write one that publishes a minimal valid statechart under the given id.

- [ ] **Step 2: Run and confirm it fails to compile**

```bash
dotnet build service/tests/Shokunin.IntegrationTests -maxcpucount:1
```

Expected: FAIL — `DefinitionQuery` has two constructor parameters, and `DefinitionKey`, `DefinitionPage`, `DefinitionSort` do not exist.

- [ ] **Step 3: Grow the domain records**

In `service/src/Shokunin.Modules.Definitions/Domain/DefinitionRecords.cs`, replace the `DefinitionQuery` record and add the new ones. `SortOrder` is reused from `Shokunin.Statecharts.Runtime` — add the `using` rather than declaring a second enum with the same meaning:

```csharp
/// <summary>Which field a listing is ordered by. The tiebreak is ALWAYS Id, whichever is chosen.</summary>
public enum DefinitionSort
{
    CreatedUtc,
    Id
}

/// <summary>One position in the total order a listing walks: the sort field's value plus the Id
/// tiebreak. Composite for the same reason EntityKey is — two definitions published in the same tick
/// are ordinary, and a single-field cursor drops tied rows across a page boundary.</summary>
public sealed record DefinitionKey(DateTime CreatedUtc, string Id);

/// <summary>Listing filters and paging. Name is a case-insensitive substring match over the id,
/// ASCII only by documented contract — see the slice design's "Known limits".</summary>
public sealed record DefinitionQuery(
    DefinitionKind? Kind,
    bool IncludeDeprecated,
    string? Name,
    DefinitionSort Sort,
    SortOrder Order,
    DefinitionKey? After,
    int Limit);

/// <summary>One page of listing rows. Next is null when this is the final page.</summary>
public sealed record DefinitionPage(IReadOnlyList<DefinitionSummary> Items, DefinitionKey? Next);
```

Change `IDefinitionStore.List` to `Task<DefinitionPage> List(DefinitionQuery query, CancellationToken ct);` and update its doc comment to say the listing is paged.

- [ ] **Step 4: Extend both stores**

In `PgDefinitionStore.List`, keep the group-max join from Task 8 and add the name filter, keyset, ordering, and `Limit + 1`:

```csharp
        var heads =
            from x in db.Definitions.AsNoTracking()
            where (kind == null || x.Kind == kind)
                  && (query.IncludeDeprecated || x.Status == active)
                  && (pattern == null || EF.Functions.ILike(x.Id, pattern))
            group x by x.Id into g
            select new { Id = g.Key, V = g.Max(x => x.Version) };

        var joined =
            from r in db.Definitions.AsNoTracking()
            join m in heads on new { r.Id, V = r.Version } equals new { m.Id, m.V }
            select r;

        joined = ApplyKeyset(joined, query);
        joined = ApplyOrder(joined, query);

        var rows = await joined.Take(query.Limit + 1).ToListAsync(ct);

        var hasMore = rows.Count > query.Limit;
        var items = (hasMore ? rows.Take(query.Limit) : rows).Select(ToSummary).ToList();
        var next = hasMore && items.Count > 0 ? new DefinitionKey(items[^1].CreatedUtc, items[^1].Id) : null;

        return new DefinitionPage(items, next);
```

with `pattern` computed above it:

```csharp
        // Escaped before it becomes a LIKE pattern. Unescaped, a caller's '%' or '_' turns the filter
        // into match-anything and quietly returns the whole catalog. The backslash escape character is
        // Postgres' default for LIKE.
        var pattern = string.IsNullOrWhiteSpace(query.Name)
            ? null
            : "%" + query.Name.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
```

Write `ApplyKeyset` and `ApplyOrder` as private static helpers over `IQueryable<DefinitionRow>`, mirroring `EfEntityQuery`'s versions exactly in shape — `CreatedUtc` comparison with an always-ascending `Id` tiebreak, and `string.Compare(r.Id, i)` for the id comparisons.

In `MongoDefinitionStore.List`, add the name match to the `$match` stage before the grouping, and the keyset, sort and limit after the `ReplaceRoot`:

```csharp
        if (!string.IsNullOrWhiteSpace(query.Name))
        {
            // Regex.Escape for the same reason Postgres needs LIKE escaping: an unescaped '.' or '*'
            // in a caller's filter would match far more than they asked for.
            filter &= builder.Regex(
                d => d.DefinitionId,
                new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(query.Name), "i"));
        }
```

- [ ] **Step 5: Update the fake and the endpoint**

`service/tests/Shokunin.IntegrationTests/Fakes/FakeDefinitionStore.cs` must satisfy the new `List` signature. Implement it with the same LINQ shape `InMemoryEntityQuery` uses — ordinal ordering, `Limit + 1` for the has-more signal — so the fake cannot disagree with the real stores about ordering.

In `ListDefinitionsEndpoint`, add `Name`, `Sort`, `Order`, `Cursor`, and `Limit` to `ListDefinitionsRequest`, add `NextCursor` to `ListDefinitionsResponse`, and mirror `ListEntitiesEndpoint`'s cursor decode/encode and fingerprint logic exactly. Keep the existing unknown-kind `400`.

- [ ] **Step 6: Run the suites**

```bash
docker compose up -d
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1
```

Expected: PASS, including the four new contract facts on both providers.

- [ ] **Step 7: Mutation-check the escaping fact**

Temporarily drop the `%`/`_` escaping from `PgDefinitionStore`'s pattern computation. Re-run `A_wildcard_in_the_name_filter_is_matched_literally`.

Expected: RED on Postgres. Restore, confirm green.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(definitions): page, sort, and filter the catalog listing

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 10: The definition id guard

**Files:**
- Create: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionId.cs`
- Modify: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionPublisher.cs`
- Modify: the `{id}` route endpoints under `service/src/Shokunin.Modules.Definitions/Transport/`
- Create: `service/tests/Shokunin.IntegrationTests/DefinitionIdGuardTests.cs`

**Interfaces:**
- Consumes: `ResourceId.Validate` from `Shokunin.SharedKernel`.
- Produces: `DefinitionId.Validate(string?) -> Result<string>`.

- [ ] **Step 1: Write the failing tests**

Create `service/tests/Shokunin.IntegrationTests/DefinitionIdGuardTests.cs`:

```csharp
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The catalog's id guard. Before it existed, a 300-character id was a 22001 string-data truncation
/// surfacing as a 500 on Postgres and a clean 201 on Mongo — a divergence in BEHAVIOR, not merely in
/// error mapping — and a '/' in an id broke the /v1/definitions/{id} route.
/// </summary>
public class DefinitionIdGuardTests(SkeletonAppFactory factory) : IClassFixture<SkeletonAppFactory>
{
    [Fact]
    public async Task An_over_long_id_is_rejected_at_publish()
    {
        var response = await factory.CreateClient().PostAsJsonAsync(
            "/v1/definitions",
            new { id = new string('x', 300), kind = "Statechart", text = "{}" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_id_containing_a_slash_is_rejected_at_publish()
    {
        var response = await factory.CreateClient().PostAsJsonAsync(
            "/v1/definitions",
            new { id = "some/id", kind = "Statechart", text = "{}" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_over_long_id_on_a_read_route_is_a_bad_request_not_a_not_found()
    {
        // An id that cannot legally exist is a malformed request, not a missing resource.
        var response = await factory.CreateClient().GetAsync($"/v1/definitions/{new string('x', 300)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
```

Match the publish request body to whatever `PublishDefinitionRequest` actually declares — read the endpoint first.

- [ ] **Step 2: Run and confirm the failures**

```bash
docker compose up -d
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~DefinitionIdGuardTests"
```

Expected: FAIL — the over-long publish returns `500` on Postgres, and the read route returns `404`.

- [ ] **Step 3: Add the guard**

Create `service/src/Shokunin.Modules.Definitions/Domain/DefinitionId.cs`:

```csharp
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// The catalog's client-supplied id, guarded by the shared ResourceId rule — the same one EntityId
/// and CommandId use, because a definition id carries the identical hazards and three copies of a
/// rule is three places for it to drift.
/// </summary>
public static class DefinitionId
{
    public const int MaxLength = ResourceId.MaxLength;

    public static Result<string> Validate(string? id) => ResourceId.Validate(id, "A definition id");
}
```

- [ ] **Step 4: Call it**

In `DefinitionPublisher`, validate the draft's id before anything else and return the error unchanged. This is the one place both providers pass through, which is why it belongs here rather than in each store.

On the `{id}` read and deprecate endpoints, validate the route value before consulting the store and return the validation error.

- [ ] **Step 5: Run the tests**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1
```

Expected: PASS, including every pre-existing definitions fact. If an existing fact publishes an id the guard now rejects, that fact was relying on unvalidated input — fix the fixture's id, not the guard.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "feat(definitions): guard client-supplied definition ids

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
```

---

## Task 11: Codegen, ADR, and the written record

**Files:**
- Modify: `tools/codegen/openapi.json`, `clients/typescript/` (both generated)
- Create: `docs/adr/0034-query-surface.md`
- Modify: `ROADMAP.md`, `NOTES.md`, `CLAUDE.md`

**Interfaces:**
- Consumes: every preceding task.
- Produces: nothing further consumes this.

- [ ] **Step 1: Regenerate the client**

```bash
docker compose up -d
bun run codegen
```

The live Postgres is required: `Program.cs` reads its connection string eagerly before `builder.Build()` and runs every schema initializer before serving.

- [ ] **Step 2: Read the generated diff before committing it**

```bash
git diff --stat tools/codegen/openapi.json clients/typescript/
git diff tools/codegen/openapi.json
```

Confirm `GET /v1/entities` appears, `GET /v1/definitions` gained `nextCursor` and its new query parameters, and that `EntitySummaryResponse` has no `data` member. An unexpected change elsewhere means an endpoint's declared shape moved without anyone intending it.

- [ ] **Step 3: Write ADR-0034**

Create `docs/adr/0034-query-surface.md` following the shape of `docs/adr/0033-command-intake.md`: Context, Decision, Consequences, Enforced by. It must record, at minimum:

- Why `IEntityQuery` is a separate, asynchronous port in the engine rather than more methods on `IEntityStore` or a service-side port.
- Why the cursor codec lives at transport and no shared paging library exists.
- The `COLLATE "C"` decision and the provider-divergence hazard it closes, naming `Id_ordering_is_byte_order_not_locale_order` as the fact that enforces it.
- The group-max join over raw SQL, citing the probe report.
- The honest correction to the ROADMAP's "no full scan" claim: the fold moved into the database, the index walk did not disappear.
- The known limits: one index rather than per-filter composites, ASCII-only name matching, no total count, no stable snapshot across pages.
- The two breaking changes to `GET /v1/definitions` and the one to `POST /v1/definitions`.
- That `assignee` was cut because no such field exists, and what it would cost to add.

- [ ] **Step 4: Update ROADMAP.md**

Mark Slice 4 complete in the arc, with a "What it cost, and what the next slice inherits" block matching the shape Slices 1 through 3 use. Correct the "Carried into slice 4 from the definition catalog" section: the scan-cost bullet's "no full scan" claim needs the correction from Step 3, and the four inherited items are now closed. Carry forward what this slice did not close, from the spec's "Follow-ons" section.

- [ ] **Step 5: Update NOTES.md and CLAUDE.md**

`NOTES.md` gains the `IEntityQuery` registration in the host-wiring contract, beside `IEntityStore`.

`CLAUDE.md` gains: the `COLLATE "C"` invariant under the persistence bullet (it is exactly the kind of silent, load-bearing detail that file exists to protect), and `EntityQueryContractTests` in the list of contract suites.

- [ ] **Step 6: Run the whole solution**

```bash
dotnet test Shokunin.sln -maxcpucount:1
```

Expected: PASS. Every project, one invocation, the flag non-negotiable.

- [ ] **Step 7: Commit and open the pull request**

```bash
git add -A
git commit -m "docs(adr): record the query surface decisions

Co-Authored-By: Claude Opus 5 <noreply@anthropic.com>"
git push -u origin feat/query-surface
```

Open the PR against `main` — the branch is protection-locked and changes land through a pull request. CI runs three jobs: `build-test`, `codegen-drift`, and `commit-lint`. `codegen-drift` fails if Step 1 was skipped or its output was not committed.

---

## Self-Review

**Spec coverage.** Every section of the spec maps to a task: assignee cut (Task 11's ADR records it, no code), the engine async port (Task 3), keyset paging with the transport-owned cursor (Tasks 3 and 6), the wire contract (Tasks 7 and 9), `COLLATE "C"` (Task 2, enforced in Tasks 4 and 9), the group-max rewrite (Task 8), the scan-cost correction (Task 11), the id guard (Task 10), the data model changes (Task 1), known limits (recorded in code comments in Tasks 1, 5, 9 and in the ADR in Task 11), breaking changes (Tasks 9 and 11), endpoints (Task 7), all five headline facts with their mutation checks (Tasks 3, 4, 6, 9), and the order of work (the task order itself).

**Two places the plan deliberately leaves the implementer to read the code first**, rather than guessing at a signature the plan cannot see: `InMemoryEntityStore`'s backing field and locking idiom (Task 3, Step 4), and `Result`'s exact member names in `CursorCodecTests` (Task 6, Step 1). Both say so explicitly and both say what to do instead of inventing a new idiom. `ListEntitiesTests`' `SeedEntities` helper (Task 7, Step 1) throws `NotImplementedException` on purpose so an unfinished fixture fails loudly rather than passing vacuously.

**Type consistency.** `EntityKey`, `EntityQuery`, `EntityPage`, `EntitySort`, `SortOrder` are declared once in Task 3 and used unchanged in Tasks 4, 5, and 7. `DefinitionKey`, `DefinitionPage`, `DefinitionSort` are declared in Task 9 and reuse `SortOrder` from the engine rather than redeclaring it. `Cursor.Encode`/`Cursor.Decode` are declared in Task 6 with the signatures Tasks 7 and 9 call. `CreatedUtc` is `DateTime` everywhere it appears.
