# Provider-Owned Schema (Slice 0.5) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Move database schema ownership to the assembly that owns the data, so a new table and its indexes can be added to an already-existing database instead of silently never appearing.

**Architecture:** A one-method `ISchemaInitializer` port in a new provider-agnostic engine assembly. EF providers implement it by running migrations; Mongo providers implement it by ensuring indexes. The host resolves every registered initializer after `builder.Build()` and awaits them before any hosted service starts. `EnsureCreated()` is deleted everywhere, including test fixtures.

**Tech Stack:** .NET 10 (SDK pinned 10.0.102), EF Core 8.0.17 (see Task 1), Npgsql, MongoDB.Driver 3.9.0, xUnit, FluentAssertions, Testcontainers.PostgreSql, EphemeralMongo.

**Spec:** `docs/superpowers/specs/2026-08-23-provider-owned-schema-design.md`

## Global Constraints

- **Never fork workflow-core.** Public extension points only. This is CLAUDE.md's one hard rule and it constrains Task 1 directly.
- **Every build and test command passes `-maxcpucount:1`.** Not optional. `dotnet test Shokunin.sln -maxcpucount:1`.
- **US English** in docs, commits, comments, identifiers, and user-facing strings.
- **Conventional Commits:** `type(scope): subject`.
- **Markdown is one line per paragraph** — never hard-wrapped to a column width. Enforced by the PostToolUse hook `.claude/hooks/check-hard-wraps.ts`.
- **`main` is protection-locked.** Work lands on the existing branch `feat/provider-owned-schema` and merges through a PR.
- **Voice rule:** commit messages, code comments, identifiers, and docs stay sober. No character, no jokes.
- **Every store-port method takes a `CancellationToken`** and threads it through every async call inside.
- Migrations history table names, fixed for this slice: `__ef_history_statecharts` (`StatechartDbContext`), `__ef_history_workflows` (`TriageDbContext`).
- Migrations assembly for `StatechartDbContext` is `Shokunin.Persistence.Postgres` — the context is provider-agnostic and lives in `Shokunin.Persistence.EntityFramework`, but migrations are provider-specific and belong in the provider assembly.

---

## File Structure

| File | Responsibility |
|---|---|
| `engine/src/Shokunin.Persistence.Abstractions/ISchemaInitializer.cs` | The one-method port. New assembly, no dependencies beyond the BCL |
| `engine/src/Shokunin.Persistence.Postgres/EfSchemaInitializer.cs` | Generic EF initializer: baseline stamping plus `MigrateAsync` |
| `engine/src/Shokunin.Persistence.Postgres/StatechartDesignTimeFactory.cs` | Design-time factory so `dotnet ef` can build `StatechartDbContext` |
| `engine/src/Shokunin.Persistence.Postgres/Migrations/` | Generated migrations for `StatechartDbContext` |
| `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs` | Ensures the `transition_log` index |
| `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriageDbContext.cs` | `triage_decisions` only, with `TriageDecisionRow` |
| `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/TriageDecisionDocument.cs` | Explicit stored shape, replacing direct domain-type mapping |
| `service/src/Shokunin.Host/Program.cs` | Runs every registered initializer after `Build()`, before `Run()` |
| `docs/adr/0029-provider-owned-schema.md` | The decision record |

---

### Task 1: EF Core 10 spike — go/no-go

This task produces a **decision plus a written finding**, not necessarily kept code. `dotnet list package --include-transitive` on `Shokunin.Persistence.Postgres` shows `WorkflowCore.Persistence.PostgreSQL 3.14.0` pulling `WorkflowCore.Persistence.EntityFramework 3.14.0` and `Microsoft.EntityFrameworkCore 8.0.17` into this process. Central package management unifies the graph, so bumping our pins bumps what workflow-core loads, across two majors of breaking changes, in a library we may not fork.

**Files:**
- Modify (possibly reverted): `Directory.Packages.props:21-23`
- Create: `docs/superpowers/plans/reports/2026-08-23-ef10-spike.md`

**Interfaces:**
- Consumes: nothing.
- Produces: a decision consumed by Tasks 2, 7, and 9 — either `EF10` (EF Core 10, rely on EF's built-in migration lock, add the `has-pending-model-changes` CI job) or `LEASE` (stay on EF 8.0.17, wrap each initializer in a `Shokunin.Locking` lease, no CI job).

- [ ] **Step 1: Record the current baseline**

Run and save the output — you need it to tell a pre-existing failure from one the bump caused.

```bash
dotnet test Shokunin.sln -maxcpucount:1 2>&1 | tail -40
```

Expected: all green. If anything is red before you change a line, stop and report it — issue #26 tracks a known intermittent `StaleEnterStateReadTests` failure, and a fresh red anywhere else is not yours to absorb silently.

- [ ] **Step 2: Bump the pins**

In `Directory.Packages.props`, change these three lines and leave the surrounding comment in place (it explains the constraint you are testing):

```xml
    <PackageVersion Include="Microsoft.EntityFrameworkCore" Version="10.0.0" />
    <PackageVersion Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="10.0.0" />
    <PackageVersion Include="Npgsql" Version="10.0.0" />
```

If those exact versions do not exist on nuget.org, use the latest stable 10.x for each and record which you used.

- [ ] **Step 3: Build and look for unification warnings**

```bash
dotnet build Shokunin.sln -maxcpucount:1 2>&1 | grep -iE "NU1605|NU1701|warning|error" | head -30
```

A downgrade or conflict warning naming `WorkflowCore.Persistence.EntityFramework` is direct evidence for `LEASE`. Record it verbatim.

- [ ] **Step 4: Run the full suite**

```bash
dotnet test Shokunin.sln -maxcpucount:1 2>&1 | tail -60
```

- [ ] **Step 5: Specifically exercise workflow-core's Postgres persistence**

A clean compile proves nothing here — the failure mode is a runtime `MissingMethodException` or `TypeLoadException` thrown from inside workflow-core. `TriageWorkflowTests` drives a real workflow through workflow-core's Postgres persistence end to end, so it is the decisive test.

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~TriageWorkflowTests" 2>&1 | tail -40
```

- [ ] **Step 6: Decide and write the finding**

Write `docs/superpowers/plans/reports/2026-08-23-ef10-spike.md` recording: the versions tried, the build warnings verbatim, the suite result, the `TriageWorkflowTests` result, and the decision as the literal token `EF10` or `LEASE` on its own line.

Decide `EF10` only if the full suite is green **and** `TriageWorkflowTests` passes. Anything else is `LEASE`. A flaky-looking failure inside workflow-core is `LEASE` — this is not the slice to debug someone else's ORM upgrade.

- [ ] **Step 7: If LEASE, revert the pins**

```bash
git checkout Directory.Packages.props
```

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "chore(persistence): record EF Core 10 upgrade spike finding"
```

---

### Task 2: The ISchemaInitializer port

**Files:**
- Create: `engine/src/Shokunin.Persistence.Abstractions/Shokunin.Persistence.Abstractions.csproj`
- Create: `engine/src/Shokunin.Persistence.Abstractions/ISchemaInitializer.cs`
- Modify: `Shokunin.sln`

**Interfaces:**
- Consumes: Task 1's decision (only to know whether a lease wrapper is needed later; the port itself is identical either way).
- Produces: `Shokunin.Persistence.Abstractions.ISchemaInitializer`, with the single method `Task Initialize(CancellationToken ct)`. Tasks 3, 4, 6, and 7 all depend on this exact name and signature.

- [ ] **Step 1: Create the project**

```bash
dotnet new classlib -o engine/src/Shokunin.Persistence.Abstractions -f net10.0
rm engine/src/Shokunin.Persistence.Abstractions/Class1.cs
dotnet sln Shokunin.sln add engine/src/Shokunin.Persistence.Abstractions/Shokunin.Persistence.Abstractions.csproj
```

- [ ] **Step 2: Write the port**

Create `engine/src/Shokunin.Persistence.Abstractions/ISchemaInitializer.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Persistence.Abstractions;

/// <summary>
/// Makes one store ready to be written to: tables and indexes present and current. Implemented once
/// per provider adapter assembly, by the assembly that owns the data — the engine never declares a
/// module's schema, and a module never declares the engine's (ADR-0021, ADR-0029).
/// </summary>
/// <remarks>
/// Deliberately NOT shaped as "apply ordered migrations against a history table": that is an EF
/// concept, and forcing Mongo into it would mean inventing a migrations collection to satisfy an
/// abstraction rather than a need. An EF implementation satisfies this by calling MigrateAsync; a
/// Mongo implementation satisfies it by ensuring indexes, which is idempotent and serialized
/// server-side. Both are "make the store ready", which is the only thing the host needs to ask for.
/// </remarks>
public interface ISchemaInitializer
{
    Task Initialize(CancellationToken ct);
}
```

- [ ] **Step 3: Build**

```bash
dotnet build engine/src/Shokunin.Persistence.Abstractions -maxcpucount:1
```

Expected: succeeds with no warnings.

- [ ] **Step 4: Commit**

```bash
git add -A
git commit -m "feat(persistence): add ISchemaInitializer port for provider-owned schema"
```

---

### Task 3: Postgres migrations for StatechartDbContext, with baseline stamping

Microsoft Learn: "Don't call `EnsureCreatedAsync()` before `MigrateAsync()`. `EnsureCreatedAsync()` bypasses Migrations to create the schema, which causes `MigrateAsync()` to fail." Every database this repo has ever booted is in that state — real tables, no history table.

**Files:**
- Create: `engine/src/Shokunin.Persistence.Postgres/StatechartDesignTimeFactory.cs`
- Create: `engine/src/Shokunin.Persistence.Postgres/EfSchemaInitializer.cs`
- Create: `engine/src/Shokunin.Persistence.Postgres/Migrations/` (generated)
- Modify: `engine/src/Shokunin.Persistence.Postgres/PostgresPersistenceRegistration.cs:38`
- Modify: `Directory.Packages.props`
- Test: `engine/tests/Shokunin.Persistence.Postgres.Tests/EfSchemaInitializerTests.cs`

**Interfaces:**
- Consumes: `ISchemaInitializer` from Task 2.
- Produces: `EfSchemaInitializer<TContext>` (public sealed, constructor `(TContext db, string firstTableName)`), and `PostgresPersistenceRegistration.AddPostgresPersistence` now registering `ISchemaInitializer`. Tasks 4, 7, and 8 depend on the generic type name and constructor shape.

- [ ] **Step 1: Add the EF design package and the ef tool**

Add to `Directory.Packages.props` beside the other EF pins, at whatever version Task 1 settled on (`8.0.17` under `LEASE`):

```xml
    <PackageVersion Include="Microsoft.EntityFrameworkCore.Design" Version="8.0.17" />
```

Reference it from `engine/src/Shokunin.Persistence.Postgres/Shokunin.Persistence.Postgres.csproj`:

```xml
    <PackageReference Include="Microsoft.EntityFrameworkCore.Design">
      <PrivateAssets>all</PrivateAssets>
      <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
    </PackageReference>
```

Then install the CLI tool, matching the EF version Task 1 settled on:

```bash
dotnet tool install --global dotnet-ef --version 8.0.17
```

- [ ] **Step 2: Write the design-time factory**

`dotnet ef` has to construct the context without the host. The connection string here is used only by tooling and never at runtime.

Create `engine/src/Shokunin.Persistence.Postgres/StatechartDesignTimeFactory.cs`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Lets "dotnet ef migrations add" construct <see cref="StatechartDbContext"/> outside a host. The
/// connection string is design-time only: EF needs a provider configured to generate provider-
/// specific SQL, and never opens this connection during "migrations add".
/// </summary>
public sealed class StatechartDesignTimeFactory : IDesignTimeDbContextFactory<StatechartDbContext>
{
    public StatechartDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
                })
            .Options);
}

/// <summary>The migration coordinates every call site must agree on: the registration, the design-time
/// factory, and every test fixture. A fixture that disagrees migrates into a different history table
/// and re-runs migrations that were already applied.</summary>
public static class StatechartSchema
{
    public const string HistoryTable = "__ef_history_statecharts";
    public const string MigrationsAssembly = "Shokunin.Persistence.Postgres";

    /// <summary>A table the pre-migrations EnsureCreated schema always created. Its presence is how
    /// EfSchemaInitializer recognizes a database that predates migrations.</summary>
    public const string ProbeTable = "entities";
}
```

- [ ] **Step 3: Write the failing test for baseline stamping**

Create `engine/tests/Shokunin.Persistence.Postgres.Tests/EfSchemaInitializerTests.cs`:

```csharp
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// The stamping path is exercised by this test and nothing else: every other fixture in the repo
/// starts from an empty database, where migrations simply run. If this test is weakened, nothing
/// will notice that upgrading a pre-migrations database is broken (ADR-0029).
/// </summary>
public class EfSchemaInitializerTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public EfSchemaInitializerTests(PostgresFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Initialize_creates_schema_on_an_empty_database()
    {
        await using var db = NewContext(NewDatabase());

        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);

        (await db.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
        db.Entities.Any().Should().BeFalse();
    }

    [Fact]
    public async Task Initialize_stamps_and_migrates_a_database_created_by_EnsureCreated()
    {
        var connectionString = NewDatabase();

        // Reproduce the pre-slice world exactly: schema created by EnsureCreated, so the tables are
        // real and no history table exists. Pointing MigrateAsync at this without stamping fails
        // with "relation already exists".
        await using (var legacy = NewContext(connectionString))
        {
            await legacy.Database.EnsureCreatedAsync();
            legacy.Entities.Add(new EntityRow
            {
                Id = "pre-existing", EntityType = "t", State = "s", Seq = 1,
            });
            await legacy.SaveChangesAsync();
        }

        await using var db = NewContext(connectionString);
        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);

        (await db.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        db.Entities.Single().Id.Should().Be("pre-existing");
    }

    [Fact]
    public async Task Initialize_is_idempotent()
    {
        var connectionString = NewDatabase();
        await using var db = NewContext(connectionString);
        var initializer = new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable);

        await initializer.Initialize(CancellationToken.None);
        await initializer.Initialize(CancellationToken.None);

        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }

    private string NewDatabase()
    {
        var dbName = "s" + Guid.NewGuid().ToString("N");
        using var admin = new NpgsqlConnection(_fixture.ConnectionString);
        admin.Open();
        using var create = admin.CreateCommand();
        create.CommandText = $"CREATE DATABASE \"{dbName}\"";
        create.ExecuteNonQuery();
        return new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private static StatechartDbContext NewContext(string connectionString) =>
        new(new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(connectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
            })
            .Options);
}
```

- [ ] **Step 4: Run it to verify it fails**

```bash
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1 --filter "FullyQualifiedName~EfSchemaInitializerTests" 2>&1 | tail -20
```

Expected: FAIL — `EfSchemaInitializer` does not exist.

- [ ] **Step 5: Write the initializer**

Create `engine/src/Shokunin.Persistence.Postgres/EfSchemaInitializer.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Runs one context's migrations, stamping a baseline first when it meets a database created by the
/// pre-migrations EnsureCreated path (ADR-0029).
/// </summary>
/// <remarks>
/// <para>
/// Such a database has real tables and no history table. Per Microsoft's guidance, EnsureCreated
/// "bypasses Migrations to create the schema, which causes MigrateAsync to fail" — it would try to
/// create tables that already exist. Writing the first migration's history row before migrating
/// makes the database indistinguishable from one that was created by migrations all along.
/// </para>
/// <para>
/// MigrateAsync is called with no surrounding transaction or ExecutionStrategy on purpose. From EF
/// Core 9 onward an outer transaction prevents the migration lock from being acquired and raises
/// MigrationsUserTransactionWarning; on EF 8 there is no lock to protect, and the caller serializes
/// initializers instead. Either way, wrapping this call is wrong.
/// </para>
/// </remarks>
public sealed class EfSchemaInitializer<TContext>(TContext db, string probeTable) : ISchemaInitializer
    where TContext : DbContext
{
    public async Task Initialize(CancellationToken ct)
    {
        var history = db.GetService<IHistoryRepository>();

        if (!await history.ExistsAsync(ct) && await ProbeTableExists(ct))
        {
            var baseline = db.Database.GetMigrations().First();
            var productVersion = typeof(DbContext).Assembly.GetName().Version!.ToString();

            await db.Database.ExecuteSqlRawAsync(history.GetCreateScript(), ct);
            await db.Database.ExecuteSqlRawAsync(
                history.GetInsertScript(new HistoryRow(baseline, productVersion)), ct);
        }

        await db.Database.MigrateAsync(ct);
    }

    /// <summary>Asks Postgres directly rather than through the model: to_regclass returns null for an
    /// unknown relation instead of throwing, so this is a question, not an exception handler. The
    /// column alias is required — EF's scalar SqlQueryRaw binds the result by the name "Value".</summary>
    private Task<bool> ProbeTableExists(CancellationToken ct) =>
        db.Database
            .SqlQueryRaw<bool>($"SELECT to_regclass('public.\"{probeTable}\"') IS NOT NULL AS \"Value\"")
            .SingleAsync(ct);
}
```

`probeTable` is a compile-time constant supplied by the calling assembly, never caller input, so the interpolation is not a SQL-injection surface. Add `using System.Linq;` for `First()`.

- [ ] **Step 6: Generate the baseline migration**

```bash
dotnet ef migrations add InitialCreate \
  --project engine/src/Shokunin.Persistence.Postgres \
  --context StatechartDbContext \
  --output-dir Migrations
```

Expected: creates `Migrations/<timestamp>_InitialCreate.cs` and `Migrations/StatechartDbContextModelSnapshot.cs`. Open the generated `Up()` and confirm it creates `entities`, `transition_log`, and `triage_decisions` — the same three tables `EnsureCreated` produces today, because both are generated from the same model.

- [ ] **Step 7: Wire the registration**

In `engine/src/Shokunin.Persistence.Postgres/PostgresPersistenceRegistration.cs`, replace the `AddDbContext` line and add the initializer registration:

```csharp
        services.AddDbContext<StatechartDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
        }));
        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<StatechartDbContext>(
                sp.GetRequiredService<StatechartDbContext>(), StatechartSchema.ProbeTable));
```

Registered as `AddScoped` with `TryAddEnumerable` semantics not used deliberately: the host resolves `IEnumerable<ISchemaInitializer>`, so each provider assembly adding its own registration is exactly the intent. Add `using Shokunin.Persistence.Abstractions;`.

- [ ] **Step 8: Run the tests**

```bash
dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests -maxcpucount:1 2>&1 | tail -20
```

Expected: PASS, all three new tests plus the pre-existing suite.

- [ ] **Step 9: Commit**

```bash
git add -A
git commit -m "feat(persistence): EF schema initializer with pre-migrations baseline stamping"
```

---

### Task 4: Move triage_decisions out of the engine into its own context

**Files:**
- Modify: `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs` (remove `TriageDecisions` `DbSet`, its `OnModelCreating` block, and `TriageDecisionRow`)
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriageDbContext.cs`
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriageDesignTimeFactory.cs`
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/Migrations/` (generated)
- Modify: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/PgTriageDecisionStore.cs`
- Modify: `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriagePostgresRegistration.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/PostgresTriageDecisionStoreTests.cs`
- Modify: `engine/src/Shokunin.Persistence.Postgres/Migrations/` — regenerate after the model change

**Interfaces:**
- Consumes: `EfSchemaInitializer<TContext>` and `ISchemaInitializer` from Tasks 2 and 3.
- Produces: `TriageDbContext` (public, constructor `(DbContextOptions<TriageDbContext> options)`, exposing `DbSet<TriageDecisionRow> TriageDecisions`), `TriageSchema.HistoryTable`/`MigrationsAssembly`/`ProbeTable`, and `TriagePostgresRegistration.AddTriagePostgresPersistence` registering an `ISchemaInitializer`. Task 8 depends on `TriageDbContext`'s constructor.

- [ ] **Step 1: Move the row type and its mapping**

Create `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriageDbContext.cs`, moving `TriageDecisionRow` verbatim from `StatechartDbContext.cs` and carrying its mapping across:

```csharp
using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>
/// This module's own EF context, against the SAME physical database the engine's StatechartDbContext
/// uses (ADR-0021's one store for all data). Two contexts, one database: the module owns its table
/// and its migrations, and the engine no longer declares a module's schema (ADR-0029).
/// </summary>
public class TriageDbContext(DbContextOptions<TriageDbContext> options) : DbContext(options)
{
    public DbSet<TriageDecisionRow> TriageDecisions => Set<TriageDecisionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TriageDecisionRow>(b =>
        {
            b.ToTable("triage_decisions");
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).HasMaxLength(200).IsRequired();
            b.Property(r => r.Severity).IsRequired();
            b.Property(r => r.RecommendedAction).IsRequired();
            b.Property(r => r.Decision).IsRequired();
            // All() sorts by this column -- the store owns order, not incidental DB return order.
            b.HasIndex(r => r.CreatedUtc);
        });
    }
}

/// <summary>EF row shape for a triage decision, kept distinct from the module's domain DTO so this
/// assembly owns its persistence shape independently of the port.</summary>
public class TriageDecisionRow
{
    public string Id { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string RecommendedAction { get; set; } = string.Empty;
    public string Decision { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Migration coordinates every call site must agree on. See StatechartSchema for why.</summary>
public static class TriageSchema
{
    public const string HistoryTable = "__ef_history_workflows";
    public const string MigrationsAssembly = "Shokunin.Modules.Workflows.Persistence.Postgres";
    public const string ProbeTable = "triage_decisions";
}
```

- [ ] **Step 2: Strip it from the engine context**

In `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs`, delete the `TriageDecisions` `DbSet` property and its doc comment, the `modelBuilder.Entity<TriageDecisionRow>(...)` block, and the `TriageDecisionRow` class with its doc comment. Nothing else in that file changes.

- [ ] **Step 3: Rebind the store**

In `PgTriageDecisionStore.cs`, change the primary constructor parameter from `StatechartDbContext db` to `TriageDbContext db`, and update the `using` from `Shokunin.Persistence.EntityFramework` to nothing (the row type is now in this assembly's own namespace). Update the class doc comment: it currently claims the rows live in the same `StatechartDbContext`; they now live in `TriageDbContext` against the same database.

- [ ] **Step 4: Add the design-time factory**

Create `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriageDesignTimeFactory.cs`, identical in shape to `StatechartDesignTimeFactory` but for `TriageDbContext` and `TriageSchema`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Workflows.Persistence.Postgres;

/// <summary>Lets "dotnet ef migrations add" construct <see cref="TriageDbContext"/> outside a host.
/// The connection string is design-time only and is never opened during "migrations add".</summary>
public sealed class TriageDesignTimeFactory : IDesignTimeDbContextFactory<TriageDbContext>
{
    public TriageDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<TriageDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
                })
            .Options);
}
```

Add the `Microsoft.EntityFrameworkCore.Design` and `Npgsql.EntityFrameworkCore.PostgreSQL` package references to this project's `.csproj` the same way Task 3 Step 1 did.

- [ ] **Step 5: Regenerate the engine migration and generate the module one**

The engine model lost a table, so its baseline must be regenerated rather than amended — there is no deployed database on migrations yet, so a clean baseline is honest and simpler than a drop-table migration.

```bash
rm -rf engine/src/Shokunin.Persistence.Postgres/Migrations
dotnet ef migrations add InitialCreate \
  --project engine/src/Shokunin.Persistence.Postgres \
  --context StatechartDbContext --output-dir Migrations

dotnet ef migrations add InitialCreate \
  --project service/src/Shokunin.Modules.Workflows.Persistence.Postgres \
  --context TriageDbContext --output-dir Migrations
```

Confirm the engine `Up()` now creates only `entities` and `transition_log`, and the module `Up()` creates only `triage_decisions`.

- [ ] **Step 6: Register the context and its initializer**

In `TriagePostgresRegistration.AddTriagePostgresPersistence`, add above the existing store registration:

```csharp
        services.AddDbContext<TriageDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
        }));
        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<TriageDbContext>(
                sp.GetRequiredService<TriageDbContext>(), TriageSchema.ProbeTable));
```

This method now needs the connection string, so change its signature to `AddTriagePostgresPersistence(this IServiceCollection services, string connectionString)` and update the single call site in `service/src/Shokunin.Host/Program.cs` to pass `connectionString`.

- [ ] **Step 7: Update the direct-instantiation test fixture**

In `service/tests/Shokunin.IntegrationTests/PostgresTriageDecisionStoreTests.cs`, replace `StatechartDbContext` with `TriageDbContext` and the `db.Database.EnsureCreated()` call with:

```csharp
        await new EfSchemaInitializer<TriageDbContext>(db, TriageSchema.ProbeTable)
            .Initialize(CancellationToken.None);
```

- [ ] **Step 8: Run the tests**

```bash
dotnet test Shokunin.sln -maxcpucount:1 2>&1 | tail -30
```

Expected: PASS. `TriageDecisionStoreContractTests` is unchanged and must still pass against both providers — that is the proof the move is invisible to the port. `OneStoreInvariantTests` must also still pass, proving two contexts against one database is still one store.

- [ ] **Step 9: Commit**

```bash
git add -A
git commit -m "refactor(persistence): move triage_decisions into the module's own context and migrations"
```

---

### Task 5: Mongo document-type retrofit for TriageDecision

`MongoTriageDecisionStore` maps the domain type `TriageDecision` directly as the stored document, so the domain class *is* the persistence schema and a property rename silently orphans every stored document. The Postgres side has always translated through a row type.

**Files:**
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/TriageDecisionDocument.cs`
- Modify: `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/MongoTriageDecisionStore.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks.
- Produces: `TriageDecisionDocument` with element names `_id`, `severity`, `recommendedAction`, `decision`, `createdUtc`. Task 6 indexes `createdUtc` and depends on that exact spelling.

- [ ] **Step 1: Write the document type**

Create `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/TriageDecisionDocument.cs`:

```csharp
using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>
/// The stored shape of a triage decision, kept distinct from the domain DTO the same way
/// PgTriageDecisionStore's TriageDecisionRow is (ADR-0029). Element names are explicit rather than
/// driver-inferred: without them the domain class IS the persistence schema, and renaming a property
/// silently orphans every stored document instead of failing.
/// </summary>
public sealed class TriageDecisionDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("severity")]
    public string Severity { get; set; } = string.Empty;

    [BsonElement("recommendedAction")]
    public string RecommendedAction { get; set; } = string.Empty;

    [BsonElement("decision")]
    public string Decision { get; set; } = string.Empty;

    [BsonElement("createdUtc")]
    public DateTime CreatedUtc { get; set; }
}
```

- [ ] **Step 2: Translate in the store**

Rewrite `MongoTriageDecisionStore`'s body to hold `IMongoCollection<TriageDecisionDocument>` and translate both ways:

```csharp
    public Task Save(TriageDecision record, CancellationToken ct) =>
        _collection.InsertOneAsync(
            new TriageDecisionDocument
            {
                Id = record.Id,
                Severity = record.Severity,
                RecommendedAction = record.RecommendedAction,
                Decision = record.Decision,
                CreatedUtc = record.CreatedUtc,
            },
            cancellationToken: ct);

    public async Task<IReadOnlyList<TriageDecision>> All(CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            FilterDefinition<TriageDecisionDocument>.Empty,
            new FindOptions<TriageDecisionDocument>
            {
                Sort = Builders<TriageDecisionDocument>.Sort.Ascending(d => d.CreatedUtc),
            },
            ct);

        var documents = await cursor.ToListAsync(ct);
        return documents.Select(d => new TriageDecision
        {
            Id = d.Id,
            Severity = d.Severity,
            RecommendedAction = d.RecommendedAction,
            Decision = d.Decision,
            CreatedUtc = d.CreatedUtc,
        }).ToList();
    }
```

Add `using System.Linq;`. The constructor's `GetCollection<TriageDecision>("triage_decisions")` becomes `GetCollection<TriageDecisionDocument>("triage_decisions")`.

- [ ] **Step 3: Run the contract tests**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~MongoTriageDecisionStoreTests" 2>&1 | tail -20
```

Expected: PASS, unchanged. `TriageDecisionStoreContractTests` is not edited — a persistence-shape change behind an unchanged contract is exactly what the shared contract test exists to make safe.

- [ ] **Step 4: Commit**

```bash
git add -A
git commit -m "refactor(persistence): translate triage decisions through an explicit Mongo document type"
```

---

### Task 6: Mongo schema initializers

**Files:**
- Create: `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs`
- Modify: `engine/src/Shokunin.Persistence.Mongo/MongoPersistenceRegistration.cs`
- Create: `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/MongoTriageSchemaInitializer.cs`
- Modify: `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/TriageMongoRegistration.cs`
- Test: `service/tests/Shokunin.IntegrationTests/MongoSchemaInitializerTests.cs`

**Interfaces:**
- Consumes: `ISchemaInitializer` from Task 2; `TriageDecisionDocument`'s `createdUtc` element name from Task 5.
- Produces: `MongoStatechartSchemaInitializer(IMongoDatabase database)` and `MongoTriageSchemaInitializer(IMongoDatabase database)`, both public sealed, both registered as `ISchemaInitializer`.

- [ ] **Step 1: Write the failing test**

Create `service/tests/Shokunin.IntegrationTests/MongoSchemaInitializerTests.cs`:

```csharp
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver;
using Shokunin.Modules.Workflows.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

public class MongoSchemaInitializerTests : IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _fixture;

    public MongoSchemaInitializerTests(TriageMongoFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Initialize_creates_the_createdUtc_index()
    {
        var database = NewDatabase();

        await new MongoTriageSchemaInitializer(database).Initialize(CancellationToken.None);

        var indexes = await ListIndexNames(database, "triage_decisions");
        indexes.Should().Contain("ix_triage_decisions_createdUtc");
    }

    [Fact]
    public async Task Initialize_is_idempotent()
    {
        var database = NewDatabase();
        var initializer = new MongoTriageSchemaInitializer(database);

        await initializer.Initialize(CancellationToken.None);
        await initializer.Initialize(CancellationToken.None);

        var indexes = await ListIndexNames(database, "triage_decisions");
        indexes.Count(n => n == "ix_triage_decisions_createdUtc").Should().Be(1);
    }

    private IMongoDatabase NewDatabase() =>
        new MongoClient(_fixture.ConnectionString).GetDatabase("s" + System.Guid.NewGuid().ToString("N"));

    private static async Task<System.Collections.Generic.List<string>> ListIndexNames(
        IMongoDatabase database, string collection)
    {
        var cursor = await database.GetCollection<BsonDocument>(collection).Indexes.ListAsync();
        var all = await cursor.ToListAsync();
        return all.Select(d => d["name"].AsString).ToList();
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~MongoSchemaInitializerTests" 2>&1 | tail -20
```

Expected: FAIL — `MongoTriageSchemaInitializer` does not exist.

- [ ] **Step 3: Write the module initializer**

Create `service/src/Shokunin.Modules.Workflows.Persistence.Mongo/MongoTriageSchemaInitializer.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>
/// Ensures this module's Mongo indexes. Mongo has no tables to create — collections appear on first
/// write — so index creation is the whole of "make the store ready" here (ADR-0029).
/// </summary>
/// <remarks>
/// No distributed lock, deliberately: createIndexes is idempotent and serialized server-side, so
/// concurrent pods are safe by construction. Wrapping this in a lease would add a failure mode to
/// solve a problem it does not have. The one case needing care is changing an EXISTING index's
/// options: recreating an index with the same name and different options throws IndexOptionsConflict
/// rather than updating in place.
/// </remarks>
public sealed class MongoTriageSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<TriageDecisionDocument>("triage_decisions").Indexes.CreateOneAsync(
            new CreateIndexModel<TriageDecisionDocument>(
                Builders<TriageDecisionDocument>.IndexKeys.Ascending(d => d.CreatedUtc),
                new CreateIndexOptions { Name = "ix_triage_decisions_createdUtc" }),
            cancellationToken: ct);
}
```

- [ ] **Step 4: Write the engine initializer**

Create `engine/src/Shokunin.Persistence.Mongo/MongoStatechartSchemaInitializer.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Ensures the statechart runtime's Mongo indexes. Closes a parity gap: the EF model has always
/// declared an index for the transition-log read path and Mongo has never had one (ADR-0029).
/// </summary>
/// <remarks>
/// Keyed on (EntityId, Seq), matching MongoEntityStore's actual read — Filter.Eq(r => r.EntityId)
/// with SortBy(r => r.Seq). NOT (EntityId, RowId): RowId is a store-owned EF column with no Mongo
/// counterpart, and an index on a field that does not exist is not an error, just an index nothing
/// uses. Element names are PascalCase because TransitionRecord is mapped directly by the driver.
/// </remarks>
public sealed class MongoStatechartSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<TransitionRecord>("transition_log").Indexes.CreateOneAsync(
            new CreateIndexModel<TransitionRecord>(
                Builders<TransitionRecord>.IndexKeys.Ascending(r => r.EntityId).Ascending(r => r.Seq),
                new CreateIndexOptions { Name = "ix_transition_log_entity_seq" }),
            cancellationToken: ct);
}
```

- [ ] **Step 5: Register both**

In `MongoPersistenceRegistration.AddMongoPersistence`, after the `IEntityStore` registration:

```csharp
        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoStatechartSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));
```

In `TriageMongoRegistration.AddTriageMongoPersistence`, alongside the store registration:

```csharp
        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoTriageSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));
```

- [ ] **Step 6: Run the tests**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~MongoSchemaInitializerTests" 2>&1 | tail -20
```

Expected: PASS.

- [ ] **Step 7: Commit**

```bash
git add -A
git commit -m "feat(persistence): Mongo schema initializers for transition log and triage indexes"
```

---

### Task 7: Host wiring — delete EnsureCreated, run initializers

**Files:**
- Modify: `service/src/Shokunin.Host/Program.cs:36-46` (the `EnsureCreated` block) and after `builder.Build()`
- Test: `service/tests/Shokunin.IntegrationTests/SchemaBootstrapTests.cs`

**Interfaces:**
- Consumes: `ISchemaInitializer` registrations from Tasks 3, 4, and 6.
- Produces: a host that has migrated every registered store before any `IHostedService` starts.

- [ ] **Step 1: Write the failing test**

Create `service/tests/Shokunin.IntegrationTests/SchemaBootstrapTests.cs`:

```csharp
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Proves the host migrates every registered store at boot — both contexts, not just the
/// one the composition root used to create by hand.</summary>
public class SchemaBootstrapTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task Both_contexts_are_fully_migrated_after_boot()
    {
        _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();

        var statecharts = scope.ServiceProvider.GetRequiredService<StatechartDbContext>();
        (await statecharts.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await statecharts.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();

        var triage = scope.ServiceProvider.GetRequiredService<TriageDbContext>();
        (await triage.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await triage.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~SchemaBootstrapTests" 2>&1 | tail -20
```

Expected: FAIL — no migrations applied, because `EnsureCreated` bypasses them.

- [ ] **Step 3: Delete the EnsureCreated block**

In `service/src/Shokunin.Host/Program.cs`, delete the entire `using (var schemaContext = new StatechartDbContext(...)) { schemaContext.Database.EnsureCreated(); }` block and its preceding comment. Remove the now-unused `using Microsoft.EntityFrameworkCore;` only if nothing else in the file needs it.

- [ ] **Step 4: Run the initializers after Build**

Immediately after `var app = builder.Build();` in `Program.cs`:

```csharp
// Schema comes from the assembly that owns the data (ADR-0029), so it can no longer be created
// pre-Build the way EnsureCreated was: the initializers are DI-resolved. Running here, after
// Build() and before Run(), keeps the ordering EnsureCreated had -- ahead of every IHostedService,
// including WorkflowsInitializer, which starts the workflow host.
using (var schemaScope = app.Services.CreateScope())
{
    foreach (var initializer in schemaScope.ServiceProvider.GetServices<ISchemaInitializer>())
    {
        await initializer.Initialize(CancellationToken.None);
    }
}
```

Add `using Shokunin.Persistence.Abstractions;` and `using System.Threading;`. Top-level statements support `await` directly.

**If Task 1 decided `LEASE`:** wrap the `foreach` body's whole loop in a `Shokunin.Locking` lease so exactly one pod migrates, following the acquisition pattern already used by the per-entity lock in `engine/src/Shokunin.Locking`. Read that assembly's public surface first and match it. If Task 1 decided `EF10`, no lease — EF's own migration lock covers it, and an outer lock is unnecessary.

- [ ] **Step 5: Run the test**

```bash
dotnet test service/tests/Shokunin.IntegrationTests -maxcpucount:1 --filter "FullyQualifiedName~SchemaBootstrapTests" 2>&1 | tail -20
```

Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "feat(host): run registered schema initializers at boot, drop EnsureCreated"
```

---

### Task 8: Purge EnsureCreated from every test fixture

A fixture on `EnsureCreated` while production runs migrations proves a schema production never gets. That is the same fake-green this slice exists to remove.

**Files:**
- Modify: `engine/tests/Shokunin.Persistence.Postgres.Tests/TestDb.cs`
- Modify: `engine/tests/Shokunin.Persistence.Postgres.Tests/PostgresEntityStoreTests.cs:24`
- Modify: `engine/tests/Shokunin.Persistence.Postgres.Tests/ConcurrentCreateTests.cs:42`
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/ActivityContextFlowProbeTests.cs:75`
- Modify: `engine/tests/Shokunin.Statecharts.Durable.Tests/ActivityFailureMarkTests.cs:104`
- Modify: any other `EnsureCreated` call site the grep in Step 1 finds

**Interfaces:**
- Consumes: `EfSchemaInitializer<TContext>`, `StatechartSchema`, `TriageSchema`.
- Produces: no new types. Every fixture now builds schema the way production does.

- [ ] **Step 1: Find every call site**

```bash
grep -rn "EnsureCreated" --include=*.cs engine service
```

Work the list exhaustively. `EfSchemaInitializerTests` is the one deliberate exception: it calls `EnsureCreatedAsync` on purpose to reproduce a pre-migrations database, and must keep doing so.

- [ ] **Step 2: Update the shared helper first**

In `engine/tests/Shokunin.Persistence.Postgres.Tests/TestDb.cs`, add the migration coordinates to the options builder and replace the class remarks, which currently explain an `EnsureCreated` subtlety that no longer applies:

```csharp
        var options = new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(isolatedConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
            })
            .Options;
```

Keep the fresh-database-per-call behavior exactly as it is: it isolates concurrent contract-test stores, which is still needed.

- [ ] **Step 3: Replace each call**

Every `db.Database.EnsureCreated();` becomes:

```csharp
        await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
            .Initialize(CancellationToken.None);
```

Where the enclosing method is not async, make it async or use the async-over-sync the surrounding fixture already uses — do not introduce `.Result` or `.Wait()` into a test fixture that has an async path available.

- [ ] **Step 4: Run the whole suite**

```bash
dotnet test Shokunin.sln -maxcpucount:1 2>&1 | tail -40
```

Expected: PASS. If `Shokunin.Statecharts.Durable.Tests` times out, read `TestTimeouts.cs` and classify the wait before touching any deadline — a completion wait scales, a window asserting something did NOT happen must not.

- [ ] **Step 5: Verify the purge**

```bash
grep -rn "EnsureCreated" --include=*.cs engine service
```

Expected: only `EfSchemaInitializerTests`, where it is deliberate.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "test(persistence): build fixture schema through migrations, not EnsureCreated"
```

---

### Task 9: ADR, docs, and CI

**Files:**
- Create: `docs/adr/0029-provider-owned-schema.md`
- Modify: `CLAUDE.md` (the persistence bullet and the configuration/working-here notes)
- Modify: `.github/workflows/` — the CI workflow file (find it in Step 4)
- Modify: `docs/adr/0021-persistence-provider-adapters-one-store.md` (a dated note that schema ownership followed)

**Interfaces:**
- Consumes: Task 1's decision, which determines whether the CI job exists.
- Produces: documentation only.

- [ ] **Step 1: Write the ADR**

Create `docs/adr/0029-provider-owned-schema.md` following the format of the existing ADRs (read `docs/adr/0028-layer-dependency-analyzer.md` for the house shape). It must record: the `EnsureCreated` defect and why it was a fake-green risk rather than an inconvenience; the `ISchemaInitializer` port and why it is not shaped like a migration runner; one context per owning assembly with separate history tables; baseline stamping for pre-migrations databases; the Mongo asymmetries — no lock needed, `IndexOptionsConflict` on a changed index, and `(EntityId, Seq)` rather than `(EntityId, RowId)`; Task 1's EF decision with its evidence; and that `EntityInstance`/`TransitionRecord` remain directly mapped on purpose, being a data migration rather than a schema one.

- [ ] **Step 2: Update CLAUDE.md**

Amend the persistence bullet under "Read before you act" to say schema is owned by the assembly that owns the data and is applied at boot through `ISchemaInitializer`, and that `EnsureCreated` is gone. Add a line under "Working here" recording that `dotnet ef` migrations for a context live in that context's provider assembly, and that adding a table means adding a migration — not editing a model and hoping.

- [ ] **Step 3: Note it on ADR-0021**

Add a dated note (`2026-08-23`) recording that the module-store split now extends to schema, closing the gap where `StatechartDbContext` declared `triage_decisions`.

- [ ] **Step 4: Add the CI job, only if Task 1 decided EF10**

```bash
ls .github/workflows/
```

Add a job alongside `build-test` and `codegen-drift` running `dotnet ef migrations has-pending-model-changes` for each context, failing on drift. **If Task 1 decided `LEASE`, skip this step entirely** — the command does not exist before EF 9. Record in the ADR that model-drift detection is deferred with the EF upgrade.

- [ ] **Step 5: Full verification**

```bash
dotnet test Shokunin.sln -maxcpucount:1 2>&1 | tail -40
dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1 2>&1 | tail -20
```

Expected: both green. Do not claim completion without pasting this output.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "docs(persistence): ADR-0029 provider-owned schema, plus CLAUDE.md and CI updates"
```

---

## Notes for the executor

**Do not regenerate the TypeScript client in this slice.** No endpoint shape changes here, so `codegen-drift` has nothing to compare. If CI's `codegen-drift` job goes red, something in this slice touched an endpoint contract and that is a bug, not a codegen chore.

**Issue #26** tracks a known intermittent `StaleEnterStateReadTests` failure. If it appears, note it and move on — it predates this work. Any *other* red is yours.

**The one test that must never be weakened** is `EfSchemaInitializerTests.Initialize_stamps_and_migrates_a_database_created_by_EnsureCreated`. It is the only coverage the stamping path will ever have, because every other fixture starts from an empty database.
