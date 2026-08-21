# Persistence Provider Rework Implementation Plan (Plan 1.5)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the persistence backend swappable — the engine and statechart runtime go provider-agnostic, Mongo becomes an adapter library, and a PostgreSQL (EF Core) adapter joins as a peer — so a deployment picks one backend at its composition root and all data lands in that one store.

**Architecture:** Provider-specific persistence lives in per-provider adapter libraries, added only when chosen (ADR-0021). A provider adapter carries the engine-level stores (workflow-core persistence + the statechart `IEntityStore`) and owns the single store resource; module stores live in per-module-per-provider assemblies that bind to that shared resource. Provider selection is a build-time composition-root choice, not a runtime switch. Invariants that decide meaning (uniqueness, casing, length) are owned in the domain, not the store.

**Tech Stack:** .NET 10, workflow-core 3.14.0 (unmodified), `WorkflowCore.Persistence.EntityFramework` / `.PostgreSQL` / `.MongoDB` 3.14.0, EF Core (as dragged by the providers) + Npgsql, Newtonsoft JSON (JObject data), xUnit + FluentAssertions, EphemeralMongo (Mongo tests) + Testcontainers.PostgreSql (Postgres tests).

**Spec:** `docs/superpowers/specs/2026-08-20-persistence-provider-rework-design.md` (and ADR-0021).

## Global Constraints

- **Never fork workflow-core** (ADR-0002). Every provider is wired through the stock `WorkflowCore.Persistence.*` packages and public `WorkflowOptions` extensions. If a member cannot be made to round-trip through a provider's public API, that is a wall to surface and solve in the adapter (a value converter / serializer registration), never a fork.
- **The engine stays provider-agnostic.** After Task 3, `Shokunin.Workflows` (and `Shokunin.Statecharts`) reference no `WorkflowCore.Persistence.*` package and no `MongoDB.Driver` / `Npgsql`. A grep proving this is a step, not an afterthought.
- **One store for all data** (ADR-0021, ADR-0018). Workflow-core instances, the statechart entity store + transition log, and every module store persist to one backend. A module store binds to the adapter's shared store resource; it never opens its own connection. No `UseMongoDB`-for-workflows-only path is left exposed.
- **.NET 10**, SDK pinned to **10.0.102** via `global.json`. Build and test with `dotnet test Shokunin.sln -maxcpucount:1` — the flag is mandatory (cross-project ephemeral-DB contention; CLAUDE.md).
- **Behavior tests, not internal counters.** Assert observable outcomes (persisted rows, store contents, workflow status, published-event effects) read fresh from the real backend. The per-entity `seq` fence in particular is asserted at the `IEntityStore` **contract** level (a stale-seq `Save` throws), never by leaning on a database's own write serialization — SQLite/one-writer backends would fake-green it (the spec's fake-green warning).
- **Contract-test both providers.** One shared abstract contract test is run against the EF/Postgres adapter (Testcontainers) and the Mongo adapter (EphemeralMongo). Domain-owned invariants (e.g. uniqueness) are asserted to hold identically on both (ADR-0021, the swapping-providers findings).
- **Central package versions:** all versions live in `Directory.Packages.props`; project files carry versionless `<PackageReference>`s. workflow-core packages stay pinned at **3.14.0** in lockstep.
- Docs: US English, no hard word-wrap (one line per paragraph).

---

### Task 1: EF adapter skeleton — `Shokunin.Persistence.EntityFramework` + `.Postgres`, workflow-core persistence proven on Postgres via Testcontainers

Stand up the EF adapter family and prove the spike result as real, shipped code: a workflow whose `Data` is a `JObject` hosts on Postgres through `AddPostgresPersistence`, runs, and its `Data` round-trips and survives a host restart. This establishes the Testcontainers fixture every later Postgres test reuses. No entity store yet (Task 2).

**Files:**
- Create: `engine/src/Shokunin.Persistence.EntityFramework/Shokunin.Persistence.EntityFramework.csproj` (references `WorkflowCore.Persistence.EntityFramework`, `Shokunin.Workflows`, `Shokunin.Statecharts`)
- Create: `engine/src/Shokunin.Persistence.Postgres/Shokunin.Persistence.Postgres.csproj` (references the EF base + `WorkflowCore.Persistence.PostgreSQL`)
- Create: `engine/src/Shokunin.Persistence.Postgres/PostgresPersistenceRegistration.cs`
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/Shokunin.Persistence.Postgres.Tests.csproj` (references Testcontainers.PostgreSql)
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresFixture.cs`
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/WorkflowDataRoundTripTests.cs`
- Modify: `Directory.Packages.props` (add `WorkflowCore.Persistence.EntityFramework` 3.14.0, `WorkflowCore.Persistence.PostgreSQL` 3.14.0, `Testcontainers.PostgreSql`)
- Modify: `Shokunin.sln` (add the three new projects)

**Interfaces:**
- Produces: `public static class PostgresPersistenceRegistration { public static IServiceCollection AddPostgresPersistence(this IServiceCollection services, string connectionString); }` in namespace `Shokunin.Persistence.Postgres`. For Task 1 it wires only `options.UsePostgreSQL(connectionString, true, true)` + the standard engine singletons; Task 2 extends it to also register `EfEntityStore` and the shared `DbContext`.
- Produces: `PostgresFixture : IAsyncLifetime` exposing `string ConnectionString` from a `PostgreSqlContainer` (Testcontainers), reused by all Postgres test classes via `IClassFixture<PostgresFixture>`.

- [ ] **Step 1: Add package versions + create the two source projects and register them in the solution**

In `Directory.Packages.props` add (versions in lockstep with the pinned core):

```xml
<PackageVersion Include="WorkflowCore.Persistence.EntityFramework" Version="3.14.0" />
<PackageVersion Include="WorkflowCore.Persistence.PostgreSQL" Version="3.14.0" />
<PackageVersion Include="Testcontainers.PostgreSql" Version="4.0.0" />
```

Create `Shokunin.Persistence.EntityFramework.csproj` and `Shokunin.Persistence.Postgres.csproj` (SDK `Microsoft.NET.Sdk`, `net10.0`, versionless `<PackageReference>`s per central management). `dotnet sln Shokunin.sln add` the new projects (SDK 10.0.102 is pinned specifically because the machine default has a `dotnet sln add` bug — CLAUDE.md).

- [ ] **Step 2: Write the failing Postgres round-trip test**

The test body is the spike, hardened. `PostgresFixture` starts a `PostgreSqlContainer`; the test hosts a one-step `IWorkflow<JObject>` whose step writes a nested object into `Data`, runs to completion on host 1, then a fresh host 2 on the same connection string reloads the instance and asserts the seeded nested structure + the step-added field survived.

```csharp
using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Persistence.Postgres;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

public sealed class RoundTripWorkflow : IWorkflow<JObject>
{
    public string Id => "pg-roundtrip";
    public int Version => 1;
    public void Build(IWorkflowBuilder<JObject> b) => b.StartWith<RoundTripStep>();
}
public sealed class RoundTripStep : StepBody
{
    public override ExecutionResult Run(IStepExecutionContext ctx)
    {
        ((JObject)ctx.Workflow.Data)["stepAdded"] = new JObject { ["arr"] = new JArray(1, 2, 3) };
        return ExecutionResult.Next();
    }
}

public class WorkflowDataRoundTripTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg;
    public WorkflowDataRoundTripTests(PostgresFixture pg) => _pg = pg;

    [Fact]
    public async Task JObject_data_round_trips_and_survives_host_restart_on_postgres()
    {
        var seed = new JObject { ["title"] = "Odysseus", ["nested"] = new JObject { ["num"] = 42 }, ["unicode"] = "οδυσσευς" };
        string id;

        using (var p1 = BuildProvider())
        {
            var host = p1.GetRequiredService<IWorkflowHost>();
            host.RegisterWorkflow<RoundTripWorkflow, JObject>();
            host.Start();
            id = await host.StartWorkflow("pg-roundtrip", seed);
            var completed = await Poll.UntilComplete(p1.GetRequiredService<IPersistenceProvider>(), id, TimeSpan.FromSeconds(30));
            host.Stop();
            completed.Status.Should().Be(WorkflowStatus.Complete);
        }
        using (var p2 = BuildProvider())
        {
            var host = p2.GetRequiredService<IWorkflowHost>();
            host.RegisterWorkflow<RoundTripWorkflow, JObject>();
            host.Start();
            var inst = await p2.GetRequiredService<IPersistenceProvider>().GetWorkflowInstance(id);
            host.Stop();
            var d = inst.Data.Should().BeOfType<JObject>().Subject;
            d["title"]!.Value<string>().Should().Be("Odysseus");
            d["nested"]!["num"]!.Value<int>().Should().Be(42);
            d["unicode"]!.Value<string>().Should().Be("οδυσσευς");
            d["stepAdded"]!["arr"]!.Type.Should().Be(JTokenType.Array);
        }
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(_pg.ConnectionString);
        services.Configure<WorkflowOptions>(o => o.UsePollInterval(TimeSpan.FromMilliseconds(100)));
        return services.BuildServiceProvider();
    }
}
```

(`Poll.UntilComplete` is the repo's standard `WaitForCompletionOrTimeout` helper — copy it into a shared `Poll` test-util in this project, verbatim from `TimerDurabilityTests`.) `PostgresFixture` mirrors `SkeletonAppFactory`'s Mongo lifecycle but with `new PostgreSqlBuilder().Build()` and `await _container.StartAsync()`.

- [ ] **Step 3: Run it — verify it fails to compile (`AddPostgresPersistence` does not exist)**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~WorkflowDataRoundTripTests"`
Expected: FAIL — `AddPostgresPersistence` / `PostgresFixture` not found.

- [ ] **Step 4: Implement `PostgresFixture` and `AddPostgresPersistence`**

`AddPostgresPersistence` wires the workflow host on Postgres plus the standard engine singletons (mirror `WorkflowsModule.Register`'s non-Mongo half — `IBinderRegistry`, `IStepSchemaProvider`, `IStepErrorPolicyStore`, `IStepTypeRegistry` are the caller's concern and are NOT wired here; this method owns only persistence):

```csharp
using Microsoft.Extensions.DependencyInjection;
using WorkflowCore.Interface;

namespace Shokunin.Persistence.Postgres;

public static class PostgresPersistenceRegistration
{
    public static IServiceCollection AddPostgresPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddWorkflow(o => o.UsePostgreSQL(connectionString, canCreateDB: true, canMigrateDB: true));
        // Task 2 extends this: register the shared DbContext + EfEntityStore here.
        return services;
    }
}
```

- [ ] **Step 5: Run it — verify PASS (JObject round-trips + survives restart on real Postgres)**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~WorkflowDataRoundTripTests"`
Expected: PASS. If `Data` returns non-`JObject` or a member is dropped, that is the ADR-0006 wall in EF form — STOP and solve it in the adapter via a serializer registration (do not fork). The spike says this passes; a failure here means the shipped wiring diverged from the spike.

- [ ] **Step 6: Commit**

```bash
git add Directory.Packages.props Shokunin.sln engine/src/Shokunin.Persistence.EntityFramework engine/src/Shokunin.Persistence.Postgres engine/tests/Shokunin.Persistence.Postgres.Tests
git commit -m "feat(persistence): EF/Postgres adapter skeleton — JObject workflow data round-trips on Postgres (Testcontainers)"
```

---

### Task 2: `EfEntityStore : IEntityStore` on the EF base + the shared entity-store contract test (Postgres)

Implement the statechart `IEntityStore` (ADR-0018) on EF: a `DbContext` owning the entity table and the transition log, the entity `data` mapped as a serialized `JObject`, and the `seq` optimistic-concurrency fence enforced in `Save`. Write the reusable abstract contract test that pins the store's behavior, and run it against Postgres. This is where the anti-fake-green `seq` assertion lives.

**Files:**
- Create: `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs`
- Create: `engine/src/Shokunin.Persistence.EntityFramework/EfEntityStore.cs`
- Create: `engine/src/Shokunin.Persistence.EntityFramework/JObjectValueConverter.cs`
- Create: `engine/tests/Shokunin.Persistence.Contract.Tests/Shokunin.Persistence.Contract.Tests.csproj` (the shared contract-test library, referenced by both provider test projects)
- Create: `engine/tests/Shokunin.Persistence.Contract.Tests/EntityStoreContractTests.cs` (abstract)
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresEntityStoreTests.cs` (the Postgres subclass)
- Modify: `engine/src/Shokunin.Persistence.Postgres/PostgresPersistenceRegistration.cs` (register `StatechartDbContext` + `EfEntityStore`)

**Interfaces:**
- Consumes: `Shokunin.Statecharts.Runtime.{IEntityStore, EntityInstance, TransitionRecord, EntityStatus, ConcurrencyException}` (Plan 1).
- Produces: `public sealed class EfEntityStore(StatechartDbContext db) : IEntityStore`. The DbContext is the **shared store resource** module persistence assemblies (Task 5) bind to. `EntityStoreContractTests` is `public abstract class` with `protected abstract IEntityStore NewStore();` and one green-per-behavior `[Fact]` set (see steps).
- Contract (the exact `IEntityStore` shape from Plan 1): `EntityInstance? Load(string id)`, `void Create(EntityInstance)`, `void Save(EntityInstance)` (requires `entity.Seq == stored.Seq`; advances stored to `Seq+1`), `void AppendLog(TransitionRecord)`, `IReadOnlyList<TransitionRecord> Log(string id)`.

- [ ] **Step 1: Write the abstract contract test first (the behavior every store must satisfy)**

These mirror `InMemoryEntityStoreTests` (Plan 1) but as an abstract base both providers inherit. The `seq`-fence test is load-bearing and must assert the throw, not a database race:

```csharp
public abstract class EntityStoreContractTests
{
    protected abstract IEntityStore NewStore();

    [Fact] public void Load_returns_null_for_missing() => NewStore().Load("nope").Should().BeNull();

    [Fact] public void Create_then_load_round_trips_data()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "feature", State = "plan",
            Status = EntityStatus.InProgress, Data = new JObject { ["title"] = "x", ["n"] = 42 }, Seq = 0 });
        var e = s.Load("e1")!;
        e.State.Should().Be("plan");
        e.Data["n"]!.Value<int>().Should().Be(42);
    }

    [Fact] public void Save_with_matching_seq_advances_the_fence()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
        var e = s.Load("e1")!; e.State = "b"; s.Save(e);
        s.Load("e1")!.Seq.Should().Be(1);
    }

    [Fact] public void Save_with_stale_seq_throws_and_does_not_write()   // THE anti-fake-green gate
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
        var first = s.Load("e1")!; var second = s.Load("e1")!;   // two readers at seq 0
        first.State = "b"; s.Save(first);                        // one wins, seq -> 1
        second.State = "c";
        var act = () => s.Save(second);                          // stale seq 0
        act.Should().Throw<ConcurrencyException>();
        s.Load("e1")!.State.Should().Be("b");                    // loser's write did not land
    }

    [Fact] public void Log_appends_and_reads_back_in_order()
    {
        var s = NewStore();
        s.AppendLog(new TransitionRecord("e1", 0, "a", "go", null, "b", "user:x", DateTimeOffset.UnixEpoch));
        s.AppendLog(new TransitionRecord("e1", 1, "b", "go", null, "c", null, DateTimeOffset.UnixEpoch));
        s.Log("e1").Select(r => r.To).Should().ContainInOrder("b", "c");
    }
}
```

- [ ] **Step 2: Write the Postgres subclass + run to confirm RED (no `EfEntityStore` yet)**

```csharp
public class PostgresEntityStoreTests : EntityStoreContractTests, IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg;
    public PostgresEntityStoreTests(PostgresFixture pg) => _pg = pg;
    protected override IEntityStore NewStore()
    {
        // fresh schema per store instance via a unique EF schema/db-name off _pg.ConnectionString; see PostgresFixture helper
        var db = TestDb.NewStatechartDbContext(_pg.ConnectionString);
        db.Database.EnsureCreated();
        return new EfEntityStore(db);
    }
}
```

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~PostgresEntityStoreTests"` → FAIL (types missing).

- [ ] **Step 3: Implement `JObjectValueConverter`, `StatechartDbContext`, `EfEntityStore`**

`JObjectValueConverter : ValueConverter<JObject,string>` serializes with `JObject.ToString(Formatting.None)` / `JObject.Parse`. `StatechartDbContext` maps an `entities` table (`Id` key, `EntityType`, `State`, `Status`, `Data` via the converter — a `text`/`jsonb` column, `Seq`, `ClosedAt`) and a `transition_log` table (append-only). `EfEntityStore.Save` reads the stored row's `Seq`, throws `ConcurrencyException` on mismatch, else sets `Seq+1` and saves. Model the seq check on `InMemoryEntityStore.Save` (Plan 1) so behavior is identical; do NOT rely on EF's own `[ConcurrencyCheck]`/`xmin` — the check is explicit so the contract test proves the fence, not the database's row-versioning (fake-green guard).

- [ ] **Step 4: Register the DbContext + store in `AddPostgresPersistence`**

Extend the Task 1 method: `services.AddDbContext<StatechartDbContext>(o => o.UseNpgsql(connectionString))` (scoped) and `services.AddScoped<IEntityStore, EfEntityStore>()`. The `StatechartDbContext` is now the shared store resource for module persistence (Task 5).

- [ ] **Step 5: Run — verify the full contract passes on Postgres**

Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~PostgresEntityStoreTests"` → PASS (all contract facts).

- [ ] **Step 6: Commit**

```bash
git add engine/src/Shokunin.Persistence.EntityFramework engine/src/Shokunin.Persistence.Postgres engine/tests/Shokunin.Persistence.Contract.Tests engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresEntityStoreTests.cs
git commit -m "feat(persistence): EfEntityStore on shared DbContext + shared IEntityStore contract test (Postgres green)"
```

---

### Task 3: Extract Mongo out of the engine into `Shokunin.Persistence.Mongo` (behavior-preserving)

Move the Mongo-specific code out of `Shokunin.Workflows` into a new adapter so the engine is provider-agnostic. The existing Mongo-backed suites are the safety net — they must stay green with only reference changes.

**Files:**
- Create: `engine/src/Shokunin.Persistence.Mongo/Shokunin.Persistence.Mongo.csproj` (references `WorkflowCore.Persistence.MongoDB`, `MongoDB.Driver` + Snappier pin, `Shokunin.Workflows`, `Shokunin.Statecharts`)
- Move: `engine/src/Shokunin.Workflows/Persistence/ScopedWorkflowDataSerialization.cs` → `engine/src/Shokunin.Persistence.Mongo/ScopedWorkflowDataSerialization.cs`
- Move: `engine/src/Shokunin.Workflows/Persistence/JObjectBsonSerializer.cs` → `engine/src/Shokunin.Persistence.Mongo/JObjectBsonSerializer.cs`
- Create: `engine/src/Shokunin.Persistence.Mongo/MongoPersistenceRegistration.cs` (`AddMongoPersistence`)
- Modify: `engine/src/Shokunin.Workflows/Shokunin.Workflows.csproj` (remove `WorkflowCore.Persistence.MongoDB`, `MongoDB.Driver`, the Snappier pin)
- Modify: the engine test projects (`Shokunin.Workflows.Tests`, `Shokunin.Workflows.SerializationTests`) and the service to reference `Shokunin.Persistence.Mongo` where they used the moved types
- Modify: `Shokunin.sln` (add the project)

**Interfaces:**
- Produces: `public static class MongoPersistenceRegistration { public static IServiceCollection AddMongoPersistence(this IServiceCollection services, string connectionString, string databaseName); }` — wires `options.UseMongoDB(...)`, calls `ScopedWorkflowDataSerialization.EnsureRegistered()`, and (Task 4) registers `MongoEntityStore`. Namespace `Shokunin.Persistence.Mongo`. The moved types keep their public API and namespaces change from `Shokunin.Workflows.Persistence` to `Shokunin.Persistence.Mongo` (update `using`s at call sites).

- [ ] **Step 1: Capture the green baseline** — Run the Mongo-backed suites and record PASS: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~SerializationTests|FullyQualifiedName~TimerDurabilityTests|FullyQualifiedName~WaitForDurabilityTests"`.
- [ ] **Step 2: Create the Mongo project; move the two files verbatim** (only the namespace changes). Add the project to the solution.
- [ ] **Step 3: Add `AddMongoPersistence`** (mirror the Mongo half of `WorkflowsModule.Register` + the `EnsureRegistered()` call from `WorkflowsInitializer`).
- [ ] **Step 4: Strip Mongo from the engine csproj**; update every reference (engine tests, SerializationTests, service) to `using Shokunin.Persistence.Mongo;` and a project reference to the adapter.
- [ ] **Step 5: Prove the engine is clean** — Run and expect ZERO hits: `git grep -nE "WorkflowCore\.Persistence|MongoDB\.Driver|Npgsql" -- engine/src/Shokunin.Workflows engine/src/Shokunin.Statecharts`. Any hit is an incomplete extraction (Global Constraints).
- [ ] **Step 6: Re-run the Step 1 baseline suites — identical PASS.** Then full solution: `dotnet test Shokunin.sln -maxcpucount:1`.
- [ ] **Step 7: Commit**

```bash
git add -A && git commit -m "refactor(persistence): extract Mongo out of the engine into Shokunin.Persistence.Mongo (engine now provider-agnostic)"
```

---

### Task 4: `MongoEntityStore : IEntityStore` + the entity-store contract test on Mongo

Give the Mongo adapter its `IEntityStore` and run the SAME `EntityStoreContractTests` against it (EphemeralMongo). After this, both providers pass one contract.

**Files:**
- Create: `engine/src/Shokunin.Persistence.Mongo/MongoEntityStore.cs`
- Create: `engine/tests/Shokunin.Persistence.Mongo.Tests/Shokunin.Persistence.Mongo.Tests.csproj` (references the contract-test lib + EphemeralMongo)
- Create: `engine/tests/Shokunin.Persistence.Mongo.Tests/MongoFixture.cs` (reuse the existing EphemeralMongo fixture pattern from `Shokunin.Workflows.SerializationTests/MongoFixture.cs`)
- Create: `engine/tests/Shokunin.Persistence.Mongo.Tests/MongoEntityStoreTests.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoPersistenceRegistration.cs` (register `MongoEntityStore` against the shared Mongo database)

**Interfaces:**
- Consumes: `IEntityStore` contract (Plan 1); `EntityStoreContractTests` (Task 2).
- Produces: `public sealed class MongoEntityStore : IEntityStore` — collections `entities` and `transition_log`; the entity `Data` `JObject` persists via the moved `JObjectBsonSerializer`; `Save` enforces the `seq` fence explicitly (a `ReplaceOne` filtered on `Id` AND `Seq`, throwing `ConcurrencyException` when zero documents matched). The Mongo `IMongoDatabase` is the shared store resource for Mongo module persistence (Task 5). Mirror `MongoTriageDecisionStore`'s construction (`IMongoClient` + options).

- [ ] **Step 1: `MongoEntityStoreTests : EntityStoreContractTests, IClassFixture<MongoFixture>`**, `NewStore()` returns a `MongoEntityStore` on a fresh per-test database name. Run → RED (`MongoEntityStore` missing).
- [ ] **Step 2: Implement `MongoEntityStore`** — the seq fence is a filtered `ReplaceOne` (`Id == id && Seq == expected`); `MatchedCount == 0` → `throw new ConcurrencyException(...)`; on success the stored doc carries `Seq+1`. Explicit filter, not a Mongo optimistic-concurrency plugin (fake-green guard, same rationale as Task 2 Step 3).
- [ ] **Step 3: Register in `AddMongoPersistence`.** Run: `dotnet test Shokunin.sln -maxcpucount:1 --filter "FullyQualifiedName~MongoEntityStoreTests"` → PASS. Both providers now green on the one contract.
- [ ] **Step 4: Commit**

```bash
git add engine/src/Shokunin.Persistence.Mongo/MongoEntityStore.cs engine/src/Shokunin.Persistence.Mongo/MongoPersistenceRegistration.cs engine/tests/Shokunin.Persistence.Mongo.Tests
git commit -m "feat(persistence): MongoEntityStore + entity-store contract green on Mongo (both providers pass one contract)"
```

---

### Task 5: Module persistence assemblies — `ITriageDecisionStore` per provider, bound to the shared store

Split the triage store out of the module into one tiny assembly per provider, each binding to the adapter's shared store resource. The module keeps only the port. This is the day-one split (ADR-0021) that means no adapter is ever reopened for a new module.

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/Shokunin.Modules.Workflows.Persistence.Postgres.csproj` (references the module + `Shokunin.Persistence.EntityFramework`)
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/PgTriageDecisionStore.cs` + `TriagePostgresRegistration.cs`
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/Shokunin.Modules.Workflows.Persistence.Mongo.csproj` (references the module + `Shokunin.Persistence.Mongo`)
- Move: `service/src/Shokunin.Modules.Workflows/Infrastructure/MongoTriageDecisionStore.cs` → `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/MongoTriageDecisionStore.cs` + `TriageMongoRegistration.cs`
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` (stop registering the Mongo triage store directly; keep the `ITriageDecisionStore` port in `Domain/`)
- Create: contract test `service/tests/Shokunin.IntegrationTests/TriageDecisionStoreContractTests.cs` (abstract) + a Postgres and a Mongo subclass

**Interfaces:**
- Consumes: `ITriageDecisionStore` (module `Domain/`), `StatechartDbContext` (the shared EF store), `IMongoDatabase` (the shared Mongo store).
- Produces: `PgTriageDecisionStore(StatechartDbContext db) : ITriageDecisionStore` — triage rows live in the SAME DbContext/database as the entity store (one store for all data); add a `triage_decisions` `DbSet` to `StatechartDbContext`. `MongoTriageDecisionStore` unchanged except it now resolves the shared `IMongoDatabase`. Each assembly exposes `AddTriagePostgresPersistence(this IServiceCollection)` / `AddTriageMongoPersistence(...)` registering only the store (the shared resource is already registered by the adapter).

- [ ] **Step 1: Abstract `TriageDecisionStoreContractTests`** (mirror the existing `TriageDecisionStoreTests` round-trip: save a decision, read it back via `All`, assert the `Decision` label; add an ordering assertion so the store owns order, per the swapping-providers findings). Run → RED for the new subclasses.
- [ ] **Step 2: Move the Mongo store into its assembly; implement `PgTriageDecisionStore`; add `triage_decisions` to `StatechartDbContext`.**
- [ ] **Step 3: Wire the two registration extensions; remove the direct Mongo triage registration from `WorkflowsModule`.**
- [ ] **Step 4: Run both subclasses green.** Commit.

```bash
git add -A && git commit -m "feat(persistence): split ITriageDecisionStore into per-provider module persistence assemblies bound to the shared store"
```

---

### Task 6: Close the spike residuals — event-wait + fan-out persistence on EF/Postgres

The JObject spike covered `WorkflowInstance.Data`. Close the two it did not: `Event.EventData` / `ExecutionPointer.EventData` (the `waitFor`/publish path, ADR-0006) and multi-`Children` fan-out `ControlPersistenceData` (ADR-0013). Do it by re-running the EXISTING engine scenarios against the Postgres adapter, not new spikes.

**Files:**
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/WaitForOnPostgresTests.cs` (the `waitFor` park → `PublishEvent` → resume + payload-landing scenario from `WaitForDurabilityTests`, hosted on Postgres via the loader)
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/FanOutOnPostgresTests.cs` (a `parallel`/`schedule` definition — the ADR-0013 multi-`Children` shape — run to completion + restart on Postgres)

**Interfaces:**
- Consumes: `ShokuninDefinitionLoader`, the `waitFor` and `parallel`/`schedule` shapes (engine), `PostgresFixture`, `AddPostgresPersistence`.

- [ ] **Step 1: Port `WaitForDurabilityTests`' park/restart/resume test to Postgres** (same JSON, same assertions; host via `AddPostgresPersistence` + the loader). Run.
  - Expected PASS. If `EventData` does not round-trip, that is the ADR-0006 EventData wall in EF — solve in the adapter (serializer registration), do not fork. Record the finding.
- [ ] **Step 2: Port a fan-out (`parallel` or `schedule`) durability test to Postgres** (ADR-0013 was Mongo-`ObjectSerializer`-specific; EF's blob path likely has no analog — this test proves it). Run.
  - Expected PASS. A failure means EF cannot persist `ControlPersistenceData` for multi-`Children` steps — solve in the adapter, record it, do not fork.
- [ ] **Step 3: Commit**

```bash
git add engine/tests/Shokunin.Persistence.Postgres.Tests
git commit -m "test(persistence): EventData + fan-out ControlPersistenceData round-trip on Postgres (spike residuals closed)"
```

---

### Task 7: Delete the toy walking-skeleton scaffolding

The toy store/workflow was the walking skeleton's demo; it is not ported to two backends.

**Files:**
- Delete: `service/src/Shokunin.Modules.Workflows/Domain/ToyRecord.cs`, `Domain/IToyRecordStore.cs`, `Infrastructure/MongoToyRecordStore.cs`, `toy-workflow.json`
- Delete: `service/tests/Shokunin.IntegrationTests/ToyRecordStoreTests.cs` and the `WalkingSkeletonTests` (or repoint any still-valuable assertion at the triage workflow)
- Modify: `WorkflowsModule.cs`, `WorkflowsInitializer.cs`, the `.csproj` embed list, `StartInstanceEndpoint.cs` (remove toy registration/loading/start path)

- [ ] **Step 1: Delete the files; strip every toy reference; ensure the solution still builds.**
- [ ] **Step 2: Full suite green** (`dotnet test Shokunin.sln -maxcpucount:1`). Commit.

```bash
git add -A && git commit -m "chore(persistence): delete toy walking-skeleton store/workflow (scaffolding, not ported)"
```

---

### Task 8: Composition root — select Postgres for the running service, keep Mongo reachable, prove it end to end

Rewire the service host so persistence comes from an adapter, not from `WorkflowsModule`. The running host defaults to Postgres; the Mongo adapter stays wired and tested so the seam is proven by two live providers.

**Files:**
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs` (remove `UseMongoDB` + Mongo store registrations; keep the engine singletons + step types; call the selected adapter's `AddPostgresPersistence` + `AddTriagePostgresPersistence`, reading the provider + connection from config)
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsInitializer.cs` (drop the direct `EnsureRegistered()`; the adapter owns provider setup)
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsOptions.cs` (a `Provider` + per-provider connection settings)
- Modify: `service/src/Shokunin.Host/Shokunin.Host.csproj` (reference the chosen provider adapters — Postgres for this deployment)
- Modify: `service/tests/Shokunin.IntegrationTests/SkeletonAppFactory.cs` (stand up Postgres via Testcontainers instead of EphemeralMongo; inject `Workflows__Provider=Postgres` + the container connection string as env vars — the eager-config path, per the service-phase notes)

**Interfaces:**
- Consumes: `AddPostgresPersistence`, `AddTriagePostgresPersistence`.
- Produces: a host whose only persistence entry point is the adapter's whole-stack method; no `UseMongoDB`-for-workflows-only registration remains anywhere in the service (Global Constraints — grep as a step).

- [ ] **Step 1: Repoint `SkeletonAppFactory` to Postgres/Testcontainers**; run the existing service integration suite (triage workflow end-to-end) on Postgres. Fix wiring until green.
- [ ] **Step 2: Prove the invariant is structural** — grep the service for `UseMongoDB`/`AddMongoPersistence` and confirm the running host references only the Postgres set; a test that builds the host and resolves `IEntityStore` + `ITriageDecisionStore` asserts both come from the EF/Postgres implementations.
- [ ] **Step 3: Full solution green** (`dotnet test Shokunin.sln -maxcpucount:1`). Commit.

```bash
git add -A && git commit -m "feat(persistence): service composition root selects Postgres; one whole-stack entry point; triage e2e green on Postgres"
```

---

### Task 9: `docker-compose.yml` for the running stack

The deployable stack (a UI is the next workload) runs Postgres in Docker.

**Files:**
- Create: `docker-compose.yml` (a `postgres:16-alpine` service with a named volume; the service `Workflows__ConnectionString` points at it)
- Create/Modify: `service/src/Shokunin.Host/appsettings.Development.json` (Postgres provider + connection)
- Modify: `README.md` / `NOTES.md` (the `docker compose up` dev-run instructions)

- [ ] **Step 1: Author the compose file + dev connection config; document `docker compose up` then `dotnet run`.**
- [ ] **Step 2: Manual smoke (local, not CI):** `docker compose up -d`, run the host, start a triage workflow, confirm it completes against the compose Postgres. Commit.

```bash
git add docker-compose.yml service/src/Shokunin.Host/appsettings.Development.json README.md NOTES.md
git commit -m "chore(persistence): docker-compose Postgres for the running stack + dev-run docs"
```

---

### Task 10: Reconcile the record — ADR-0021 accepted, ADR-0006/0013 narrowed, CLAUDE.md/NOTES.md corrected

Flip the settled design into the permanent record and fix the now-false claims.

**Files:**
- Modify: `docs/adr/0021-persistence-provider-adapters-one-store.md` (Status: proposed → accepted; the "Enforcement (planned)" section becomes "Enforced by" with test + file references)
- Modify: `docs/adr/0006-scoped-jobject-serializer.md` and `docs/adr/0013-scoped-objectserializer-allowlist-for-fanout-persistence.md` (a note: these are Mongo-adapter facts; the EF adapter needs neither — Task 6 proved the round-trip)
- Modify: `CLAUDE.md` ("Only Mongo and in-memory are verified" → Mongo, Postgres (EF), and in-memory are verified; the `EnsureRegistered()` guidance moves under the Mongo adapter; add the provider-adapter + one-store rule)
- Modify: `NOTES.md` (the host wiring contract: choose one provider adapter, call its whole-stack registration; module stores bind to the shared store)
- Delete: `docs/superpowers/specs/2026-08-20-persistence-provider-rework-design.md` (scaffolding, its decisions now live in ADR-0021) and this plan file

- [ ] **Step 1: Update the ADRs, CLAUDE.md, NOTES.md; delete the spec + plan (as the kata slice did).**
- [ ] **Step 2: Final full solution green** (`dotnet test Shokunin.sln -maxcpucount:1`). Commit.

```bash
git add -A && git commit -m "docs(persistence): ADR-0021 accepted; narrow ADR-0006/0013 to the Mongo adapter; correct CLAUDE.md/NOTES.md"
```

- [ ] **Step 3: Finish the branch** — REQUIRED SUB-SKILL: Use superpowers:finishing-a-development-branch (verify tests, open the PR).

---

## Self-Review

**Spec coverage:**
- Engine goes provider-agnostic; Mongo extracted → Task 3 (with the grep gate).
- EF/Postgres adapter, workflow-core persistence → Task 1; `IEntityStore` on EF → Task 2.
- Mongo adapter `IEntityStore` → Task 4; both providers on one contract → Tasks 2+4.
- Per-module-per-provider module stores bound to the shared store (the veto) → Task 5.
- Two spike residuals (EventData, fan-out) → Task 6 (kill-switch spots).
- One store for all data, structurally enforced; no runtime switch → Tasks 5 (shared store) + 8 (single entry point + grep).
- Contract-test both providers; domain-owned invariants → Tasks 2, 4, 5.
- Toy scaffolding deleted → Task 7. docker-compose (UI next) → Task 9.
- ADR-0021 + ADR-0006/0013 + CLAUDE.md/NOTES.md → Task 10.

**Placeholder scan:** the risky, novel work carries full code (Task 1's hosting is the verified spike; Task 2's contract test + seq-fence is complete). The mechanical adapter internals (Task 2 Step 3 DbContext mapping, Task 4's `MongoEntityStore`, Task 5's stores) are specified by exact contract + the named existing template to mirror (`InMemoryEntityStore`, `MongoTriageDecisionStore`, `MongoFixture`) and are completed test-first against the real compiler and a real backend — a deliberate density gradient, most code where the risk is, not omission. The three kill-switch spots (Task 1 Step 5, Task 6 Steps 1–2) are called out because they are where an EF serialization wall would surface.

**Type consistency:** `IEntityStore` (Load/Create/Save/AppendLog/Log) is the Plan 1 shape, implemented identically by `EfEntityStore` (Task 2) and `MongoEntityStore` (Task 4) and asserted by the one `EntityStoreContractTests` (Task 2). `AddPostgresPersistence` (Task 1) is extended in place (Task 2) — same signature. The `StatechartDbContext` produced in Task 2 is the shared resource consumed by `PgTriageDecisionStore` in Task 5. `AddMongoPersistence` (Task 3) is extended by Task 4 — same signature.
```
