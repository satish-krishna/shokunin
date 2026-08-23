# Definition Catalog (Slice 1) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship an immutable, versioned definition catalog over HTTP — list, read, publish, and soft-deprecate workflow and statechart definitions — on a schema whose unique `(id, version)` index is itself guarded against silent model drift.

**Architecture:** A second module, `Shokunin.Modules.Definitions`, carrying `Domain/` and `Transport/` with no `Application/` layer, plus per-provider persistence adapters for Postgres (EF) and Mongo behind one `IDefinitionStore` port. Version assignment is arbitrated by a unique `(id, version)` index with a bounded recompute-and-retry, never by a check-then-act pre-read. A narrow `Shokunin.Modules.Definitions.Contracts` assembly carries publish-and-read across the module boundary so the Workflows module can seed `triage-workflow.json` through the catalog, and the new `SK0008` analyzer rule makes that the only legal way to cross it.

**Tech Stack:** .NET 10 (SDK pinned 10.0.102), EF Core 8.0.17 + Npgsql 8.0.11, MongoDB.Driver 3.9.0, FastEndpoints 8.2.0 + FastEndpoints.Swagger, xUnit 2.7.0 + FluentAssertions 6.12.0, Testcontainers.PostgreSql 4.0.0, EphemeralMongo 3.0.0, Roslyn analyzers on Microsoft.CodeAnalysis.CSharp 4.14.0.

**Spec:** `docs/superpowers/specs/2026-08-23-definition-catalog-design.md`

## Global Constraints

- **Never fork workflow-core.** Every customization goes through public extension points.
- **Build and test with `-maxcpucount:1`, always:** `dotnet test Shokunin.sln -maxcpucount:1`. Analyzers separately: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`.
- **EF Core is pinned to 8.0.17** by `WorkflowCore.Persistence.PostgreSQL 3.14.0`'s graph. Bumping it fails restore on `NU1605`. Nothing in this plan may raise that pin.
- **Adding or changing a mapped table, column, index, constraint, default, or max-length means adding a migration** with `dotnet ef migrations add <Name> --project <owning assembly>`. A model edit alone produces nothing on a database that already exists.
- **A context's migrations live in that context's own provider assembly**, addressed by `MigrationsAssembly` / `MigrationsHistoryTable` / `ProbeTable` constants on a `<Name>Schema` static class — never string literals repeated at a call site. Two contexts sharing one history table each read the other's rows as their own and skip real migrations.
- **`EnsureCreated()` is banned** in production and in fixtures. Schema comes from `ISchemaInitializer` implementations resolved by the host after `builder.Build()`.
- **Persistence adapters are wired explicitly at the composition root**, never through an auto-discovered `IModule`. Neither new persistence assembly may contain an `IModule` type — `ModuleDiscovery` loads and scans them.
- **Every endpoint derives from `ResultEndpoint<TRequest, TResponse>`** (`SK0001`) and declares a versioned string-literal route (`SK0003`). Both are build errors.
- **No rule line in `ArchLayers.txt` changes in this slice.** Its patterns are already wildcarded on the layer segment, and this slice is the proof of that claim. Task 8 edits one comment block in that file and nothing else; changing a rule line is a law change, reviewed as one.
- **US English** in docs, commits, comments, identifiers, and user-facing strings.
- **Conventional Commits:** `type(scope): subject`.
- **Markdown is one line per paragraph** — never hard-wrapped to a column. Enforced by the `.claude/hooks/check-hard-wraps.ts` PostToolUse hook.
- **Every endpoint stays `AllowAnonymous()`** until the auth slice.
- **`CreatedBy` comes from `ICurrentUser.Actor`, never from a request body.**

---

## Task 1: The EF model-drift gate

The catalog's only defense against two concurrent publishes minting the same version is a unique `(id, version)` index. Column-shape drift is loud — EF emits SQL naming every mapped column, so a missing migration fails on the first query. Index, unique-constraint, check-constraint, default-value, and max-length drift is completely silent: EF emits no SQL naming any of them, so `OnModelCreating` and the database can disagree forever while the suite stays green. `dotnet ef migrations has-pending-model-changes` is an EF 9 CLI command, but the machinery it calls is public on EF Core 8. This task builds that check as an xUnit fact — no container, no CLI, no version bump — and lands it on the two contexts that exist today, so Task 4 adds the catalog's own context to a gate that already works.

**Files:**
- Create: `engine/src/Shokunin.Persistence.Postgres/EfModelDriftGate.cs`
- Create: `engine/tests/Shokunin.Persistence.Postgres.Tests/StatechartModelDriftTests.cs`
- Create: `service/tests/Shokunin.IntegrationTests/TriageModelDriftTests.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks.
- Produces: `public static class Shokunin.Persistence.Postgres.EfModelDriftGate` with `public static IReadOnlyList<MigrationOperation> PendingModelChanges(DbContext db)` and `public static string Describe(IReadOnlyList<MigrationOperation> operations)`. Task 4 uses both.

- [ ] **Step 1: Spike the EF 8 differ API before writing the test**

The roadmap records these types as "verified as present, not compiled". Confirm the exact namespaces and signatures against the pinned EF Core 8.0.17 assemblies before committing to them, because guessing here costs a whole task.

The four members to confirm: `IMigrationsModelDiffer.GetDifferences(IRelationalModel?, IRelationalModel?)`, `IMigrationsAssembly.ModelSnapshot`, `IModelRuntimeInitializer.Initialize(IModel, bool, IDiagnosticsLogger<DbLoggerCategory.Model.Validation>?)`, and `IDesignTimeModel.Model`. Expected namespaces are `Microsoft.EntityFrameworkCore.Migrations` (differ, migrations assembly), `Microsoft.EntityFrameworkCore.Infrastructure` (runtime initializer, design-time model), and `Microsoft.EntityFrameworkCore.Migrations.Operations` (`MigrationOperation`).

Write Step 4's file first, build only that project, and let the compiler answer:

```bash
dotnet build engine/src/Shokunin.Persistence.Postgres -maxcpucount:1
```

If a namespace differs from the expectation above, adjust the `using` directives and record the correction in the task report. Do not change the shape of the check.

- [ ] **Step 2: Write the failing test for the engine's context**

Create `engine/tests/Shokunin.Persistence.Postgres.Tests/StatechartModelDriftTests.cs`:

```csharp
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Persistence.EntityFramework;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// The silent half of schema drift, made loud. EF emits SQL naming every mapped column, so a column
/// with no migration fails on the first query — but it emits nothing naming an index, unique
/// constraint, check constraint, default value, or max length, so editing OnModelCreating and
/// skipping "migrations add" leaves the suite green and the constraint absent. This fact diffs the
/// context's current model against its own migration snapshot and fails on any difference.
/// </summary>
/// <remarks>
/// No database and no container: IMigrationsModelDiffer works entirely off the design-time model and
/// the compiled snapshot, which is why this is a plain fact rather than an integration test. It is
/// the EF Core 8 equivalent of "dotnet ef migrations has-pending-model-changes", a CLI command that
/// arrived in EF Core 9 — the machinery, unlike the command, is public on 8.
/// </remarks>
public class StatechartModelDriftTests
{
    [Fact]
    public void StatechartDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<StatechartDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(StatechartSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(StatechartSchema.HistoryTable);
                })
            .Options;

        using var db = new StatechartDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
```

The connection string is never opened — the differ reads the model, not the database — so this fact runs with no Postgres present. If `StatechartSchema` or `StatechartDbContext` resolve from a different namespace than the two `using` directives above, fix the directives rather than the constants; `StatechartDesignTimeFactory.cs` in `engine/src/Shokunin.Persistence.Postgres` shows the canonical spelling.

- [ ] **Step 3: Run it to verify it fails**

- Run: `dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests --filter FullyQualifiedName~StatechartModelDriftTests -maxcpucount:1`
- Expected: FAIL to compile — `EfModelDriftGate` does not exist (CS0103 / CS0246).

- [ ] **Step 4: Write the gate**

Create `engine/src/Shokunin.Persistence.Postgres/EfModelDriftGate.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Answers "does this context's model differ from its own migration snapshot?" without a database, a
/// CLI, or an EF version bump (ADR-0029's model-drift gate).
/// </summary>
/// <remarks>
/// <para>
/// Column drift is self-reporting: EF names every mapped column in the SQL it emits, so a column with
/// no migration fails on the first query. Index, unique-constraint, check-constraint, default-value,
/// and max-length drift is not — EF emits no SQL naming any of them, so the model and the database
/// can disagree indefinitely while every test passes. That silent half is what a catalog arbitrating
/// concurrent writes with a unique index rests on, so it gets a gate.
/// </para>
/// <para>
/// The snapshot is a design-time model and must be finalized and runtime-initialized before it can be
/// compared: GetRelationalModel() on a raw snapshot model returns null, and the diff then reports the
/// entire schema as pending, which reads as a catastrophic failure and is really an uninitialized
/// model. The designTime:true argument is what keeps both sides on the same footing.
/// </para>
/// </remarks>
public static class EfModelDriftGate
{
    public static IReadOnlyList<MigrationOperation> PendingModelChanges(DbContext db)
    {
        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot
            ?? throw new InvalidOperationException(
                $"{db.GetType().Name} has no model snapshot. A context with no migrations cannot be "
                + "checked for drift; run 'dotnet ef migrations add' against its own provider assembly first.");

        var initializer = db.GetService<IModelRuntimeInitializer>();
        var snapshotModel = initializer.Initialize(
            ((IMutableModel)snapshot.Model).FinalizeModel(), designTime: true, validationLogger: null);

        var currentModel = db.GetService<IDesignTimeModel>().Model;

        return db.GetService<IMigrationsModelDiffer>()
            .GetDifferences(snapshotModel.GetRelationalModel(), currentModel.GetRelationalModel());
    }

    /// <summary>Turns a diff into an assertion message that names the operation types, so a failure
    /// reads "AlterColumnOperation, CreateIndexOperation" rather than "expected empty".</summary>
    public static string Describe(IReadOnlyList<MigrationOperation> operations) =>
        operations.Count == 0
            ? "the model matches its snapshot"
            : "the model has drifted from its migration snapshot. Run 'dotnet ef migrations add <Name> "
              + "--project <the owning provider assembly>'. Pending operations: "
              + string.Join(", ", operations.Select(o => o.GetType().Name));
}
```

- [ ] **Step 5: Run it to verify it passes**

- Run: `dotnet test engine/tests/Shokunin.Persistence.Postgres.Tests --filter FullyQualifiedName~StatechartModelDriftTests -maxcpucount:1`
- Expected: PASS.

If it fails with a non-empty diff, that is a genuine finding, not a broken test: the engine's `StatechartDbContext` really has drifted. Run `dotnet ef migrations add <Name> --project engine/src/Shokunin.Persistence.Postgres` and report the drift in the task report.

- [ ] **Step 6: Write the same fact for the service's context**

Create `service/tests/Shokunin.IntegrationTests/TriageModelDriftTests.cs`:

```csharp
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Workflows.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The model-drift gate on the Workflows module's own context. See EfModelDriftGate for why
/// index and constraint drift needs a gate that column drift does not.</summary>
public class TriageModelDriftTests
{
    [Fact]
    public void TriageDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<TriageDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(TriageSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(TriageSchema.HistoryTable);
                })
            .Options;

        using var db = new TriageDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
```

- [ ] **Step 7: Run it to verify it passes**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~TriageModelDriftTests -maxcpucount:1`
- Expected: PASS.

- [ ] **Step 8: Prove the gate actually catches silent drift**

This is the step that stops the gate from being paperwork. Temporarily add a unique index to `TriageDbContext.OnModelCreating`, inside the `TriageDecisionRow` block in `service/src/Shokunin.Modules.Workflows.Persistence.Postgres/TriageDbContext.cs`, without adding a migration:

```csharp
            b.HasIndex(r => r.Decision).IsUnique();
```

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~TriageModelDriftTests -maxcpucount:1`
- Expected: FAIL, with the message naming `CreateIndexOperation`.

Then revert the edit and re-run to confirm PASS. Do not commit the temporary index.

- [ ] **Step 9: Commit**

```bash
git add engine/src/Shokunin.Persistence.Postgres/EfModelDriftGate.cs engine/tests/Shokunin.Persistence.Postgres.Tests/StatechartModelDriftTests.cs service/tests/Shokunin.IntegrationTests/TriageModelDriftTests.cs
git commit -m "test(persistence): gate silent EF model drift on both existing contexts"
```

---

## Task 2: The Definitions module's domain vocabulary and port

The records, the enums, the content hash, and the `IDefinitionStore` port — everything Tasks 3 through 7 name, with no implementation behind it yet. `Result<Unit>` needs a `Unit` the Definitions module is allowed to see: the existing `Shokunin.Modules.Workflows.Infrastructure.Unit` is another module's Infrastructure layer, which `SK0008` (Task 8) will forbid outright and `SK0004` already frowns on, so a `Unit` lands in `Shokunin.SharedKernel` alongside `Result` and `Error`. The Workflows one stays where it is: it is a step-output marker consumed by `SchemaStep`, not a `Result` payload, and merging the two means editing engine-facing step code for no gain.

**Files:**
- Create: `service/src/Shokunin.SharedKernel/Unit.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Shokunin.Modules.Definitions.csproj`
- Create: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionKind.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionStatus.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionRecords.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionContentHash.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Domain/IDefinitionStore.cs`
- Create: `service/tests/Shokunin.IntegrationTests/DefinitionContentHashTests.cs`
- Modify: `Shokunin.sln`
- Modify: `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`

**Interfaces:**
- Consumes: nothing from earlier tasks.
- Produces: `Shokunin.SharedKernel.Unit` (`sealed record`, `static readonly Unit Value`); `Shokunin.Modules.Definitions.Domain.DefinitionKind` (`Workflow`, `Statechart`); `DefinitionStatus` (`Active`, `Deprecated`); `DefinitionDraft(string Id, DefinitionKind Kind, string Text, string? CreatedBy)`; `DefinitionRecord(string Id, int Version, DefinitionKind Kind, string Text, string ContentHash, DefinitionStatus Status, DateTime CreatedUtc, string? CreatedBy)`; `DefinitionSummary(string Id, int Version, DefinitionKind Kind, string ContentHash, DefinitionStatus Status, DateTime CreatedUtc, string? CreatedBy)`; `DefinitionQuery(DefinitionKind? Kind, bool IncludeDeprecated)`; `PublishOutcome(DefinitionRecord Record, bool Created)`; `DefinitionContentHash.Of(string text)`; and the `IDefinitionStore` port with the five members listed in Step 6. Tasks 3, 4, 5, 6, and 7 all consume these.

- [ ] **Step 1: Create the module project**

Create `service/src/Shokunin.Modules.Definitions/Shokunin.Modules.Definitions.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <PackageReference Include="FastEndpoints" />
    <ProjectReference Include="..\Shokunin.SharedKernel\Shokunin.SharedKernel.csproj" />
    <ProjectReference Include="..\Shokunin.Web\Shokunin.Web.csproj" />
    <!-- Publish validates through the REAL loaders, so a definition that cannot load never enters
         the store (spec decision 4). Domain/ may reference these: the layer map forbids
         *.Domain -> *.Application, *.Transport, and *.Infrastructure, and an engine assembly is
         none of those. -->
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Workflows\Shokunin.Workflows.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Statecharts\Shokunin.Statecharts.csproj" />
  </ItemGroup>
</Project>
```

Add it to the solution:

```bash
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Definitions/Shokunin.Modules.Definitions.csproj
```

Then reference it from the integration test project by adding this line to the `ItemGroup` of `ProjectReference` entries in `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`:

```xml
    <ProjectReference Include="..\..\src\Shokunin.Modules.Definitions\Shokunin.Modules.Definitions.csproj" />
```

- [ ] **Step 2: Write the failing content-hash test**

Create `service/tests/Shokunin.IntegrationTests/DefinitionContentHashTests.cs`:

```csharp
using FluentAssertions;
using Shokunin.Modules.Definitions.Domain;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The hash is what makes publish idempotent, which is what stops the boot seeder minting a
/// new version on every process start. So it gets facts of its own rather than being trusted because
/// it is "just SHA-256".</summary>
public class DefinitionContentHashTests
{
    [Fact]
    public void Identical_text_hashes_identically()
    {
        DefinitionContentHash.Of("{\"a\":1}").Should().Be(DefinitionContentHash.Of("{\"a\":1}"));
    }

    [Fact]
    public void Different_text_hashes_differently()
    {
        DefinitionContentHash.Of("{\"a\":1}").Should().NotBe(DefinitionContentHash.Of("{\"a\":2}"));
    }

    [Fact]
    public void Whitespace_is_significant_because_the_stored_text_is_verbatim()
    {
        // Deliberate: the catalog stores the raw bytes Slice 2 replays for a pinned entity, so
        // "same definition, reformatted" is a genuinely different definition, not a false positive.
        DefinitionContentHash.Of("{\"a\":1}").Should().NotBe(DefinitionContentHash.Of("{ \"a\": 1 }"));
    }

    [Fact]
    public void Hash_is_lowercase_hex_of_the_sha256_digest()
    {
        DefinitionContentHash.Of("")
            .Should().Be("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    }
}
```

- [ ] **Step 3: Run it to verify it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~DefinitionContentHashTests -maxcpucount:1`
- Expected: FAIL to compile — `DefinitionContentHash` and the `Shokunin.Modules.Definitions.Domain` namespace do not exist.

- [ ] **Step 4: Write `Unit` and the domain vocabulary**

Create `service/src/Shokunin.SharedKernel/Unit.cs`:

```csharp
namespace Shokunin.SharedKernel;

/// <summary>The payload of a Result that succeeds without returning anything — "it worked, there is
/// nothing to hand back" — so a void-shaped operation still travels through the same Result envelope
/// every other operation uses instead of inventing a second failure channel.</summary>
/// <remarks>Distinct from Shokunin.Modules.Workflows.Infrastructure.Unit, which is a SchemaStep
/// output marker meaning "no write-back to Data". Same name, different job, different layer: that one
/// is consumed by the engine's step machinery and this one by Result, and merging them would drag a
/// module's Infrastructure type into the shared kernel to save a five-line file.</remarks>
public sealed record Unit
{
    public static readonly Unit Value = new();
}
```

Create `service/src/Shokunin.Modules.Definitions/Domain/DefinitionKind.cs`:

```csharp
namespace Shokunin.Modules.Definitions.Domain;

/// <summary>Which engine a definition belongs to, and therefore which loader validates it at publish.
/// Named "Kind" rather than "Type" so it never reads as System.Type at a call site.</summary>
public enum DefinitionKind
{
    Workflow,
    Statechart,
}
```

Create `service/src/Shokunin.Modules.Definitions/Domain/DefinitionStatus.cs`:

```csharp
namespace Shokunin.Modules.Definitions.Domain;

/// <summary>Deprecation is a flag, never a delete. A hard delete would strand every entity pinned to
/// that version and fail at dispatch time, far from the delete that caused it — so a deprecated
/// version stops appearing in the default listing and cannot be pinned by new entities, while
/// remaining readable forever.</summary>
public enum DefinitionStatus
{
    Active,
    Deprecated,
}
```

Create `service/src/Shokunin.Modules.Definitions/Domain/DefinitionRecords.cs`:

```csharp
using System;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>A publish request as the domain sees it. CreatedBy is supplied by the caller of the port
/// from ICurrentUser.Actor, never read from a request body: an unattributed publish is better than
/// one attributed to whatever the body claimed.</summary>
public sealed record DefinitionDraft(string Id, DefinitionKind Kind, string Text, string? CreatedBy);

/// <summary>One stored version, in full. Text is the raw JSON verbatim — these are the bytes Slice 2
/// replays for an entity pinned to this version, so nothing normalizes or reformats them.</summary>
public sealed record DefinitionRecord(
    string Id,
    int Version,
    DefinitionKind Kind,
    string Text,
    string ContentHash,
    DefinitionStatus Status,
    DateTime CreatedUtc,
    string? CreatedBy);

/// <summary>A listing row: everything in DefinitionRecord except the text, which no listing needs and
/// every listing would be dominated by.</summary>
public sealed record DefinitionSummary(
    string Id,
    int Version,
    DefinitionKind Kind,
    string ContentHash,
    DefinitionStatus Status,
    DateTime CreatedUtc,
    string? CreatedBy);

/// <summary>Listing filters. No paging: keyset paging arrives with IEntityQuery in Slice 4, and
/// inventing a second paging idiom for a catalog this small is the wrong bet.</summary>
public sealed record DefinitionQuery(DefinitionKind? Kind, bool IncludeDeprecated);

/// <summary>What a publish did. Created distinguishes "minted version N" from "your content already
/// was version N", which the two calls cannot otherwise tell apart — a content-hash match returns a
/// perfectly ordinary record. The HTTP surface needs it to choose 201 over 200, and the alternative is
/// an extra read on the publish path to reconstruct a fact the store already knew.</summary>
public sealed record PublishOutcome(DefinitionRecord Record, bool Created);
```

Create `service/src/Shokunin.Modules.Definitions/Domain/DefinitionContentHash.cs`:

```csharp
using System;
using System.Security.Cryptography;
using System.Text;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>SHA-256 of the definition text, lowercase hex. Publish compares this against the current
/// latest version and returns that version unchanged on a match, which is what stops the boot seeder
/// minting an identical new version on every single process start.</summary>
public static class DefinitionContentHash
{
    public static string Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
```

- [ ] **Step 5: Run the test to verify it passes**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~DefinitionContentHashTests -maxcpucount:1`
- Expected: PASS, four facts.

- [ ] **Step 6: Write the port**

Create `service/src/Shokunin.Modules.Definitions/Domain/IDefinitionStore.cs`:

```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// The catalog's persistence port, shaped by what the module does rather than by what a query
/// language can express — deliberately not IRepository&lt;T&gt;.
/// </summary>
/// <remarks>
/// <para>
/// Publish owns version assignment, and it owns it because the STORE is the only place that can
/// arbitrate it. Two concurrent publishes for the same id both compute max + 1 and both try to write
/// the same version; a check-then-act guard in a caller races by construction. Each implementation
/// therefore writes against a unique (id, version) index and retries a bounded number of times on the
/// violation, which is why this method is on the port at all instead of being assembled from a Latest
/// and an Insert.
/// </para>
/// <para>
/// Immutability is structural: no member here mutates Text. Update means a new version; delete means
/// Deprecate.
/// </para>
/// </remarks>
public interface IDefinitionStore
{
    /// <summary>Assigns the next version and stores the draft (Created true), or returns the existing
    /// latest version unchanged when its Kind and ContentHash already match the draft's (Created false).
    /// Returns Error.Conflict when the bounded retry is exhausted.</summary>
    Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct);

    /// <summary>The latest version of each id matching the query, newest first by id. Deprecated
    /// versions are excluded unless the query asks for them.</summary>
    Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct);

    /// <summary>The latest ACTIVE version of one id. Error.NotFound when the id is unknown or every
    /// version of it is deprecated.</summary>
    Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct);

    /// <summary>One exact version, readable even when deprecated — an entity pinned to a deprecated
    /// version must keep resolving for its whole life.</summary>
    Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct);

    /// <summary>Flips one version to Deprecated. Idempotent when already deprecated; Error.NotFound
    /// when the version does not exist.</summary>
    Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct);
}
```

- [ ] **Step 7: Build to verify the port compiles**

- Run: `dotnet build service/src/Shokunin.Modules.Definitions -maxcpucount:1`
- Expected: build succeeded, zero warnings.

`SK0005` fails every build in a project that cannot see `ArchLayers.txt`. If it fires, the new project is not picking up `service/src/Directory.Build.props` — confirm the project sits under `service/src/` and that the props file's `AdditionalFiles` item is intact. Do not add a project-local workaround.

- [ ] **Step 8: Commit**

```bash
git add service/src/Shokunin.SharedKernel/Unit.cs service/src/Shokunin.Modules.Definitions service/tests/Shokunin.IntegrationTests/DefinitionContentHashTests.cs service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj Shokunin.sln
git commit -m "feat(definitions): domain vocabulary and the catalog persistence port"
```

---

## Task 3: `DefinitionPublisher`, the domain service that validates through the real loaders

A definition that cannot load must never enter the store, so a successful `GET` always returns something loadable. The alternative pushes the failure into Slice 2's runtime, where it surfaces as a dispatch fault instead of a `400`. `DefinitionPublisher` lives in `Domain/` because `Application/` stays empty, and it exists as a type at all — rather than as logic inlined into the endpoint — because it has two callers: the `POST` endpoint (Task 6) and the startup seeder (Task 7).

**Files:**
- Create: `service/src/Shokunin.Modules.Definitions/Domain/DefinitionPublisher.cs`
- Create: `service/tests/Shokunin.IntegrationTests/Fakes/FakeDefinitionStore.cs`
- Create: `service/tests/Shokunin.IntegrationTests/DefinitionPublisherTests.cs`

**Interfaces:**
- Consumes: `IDefinitionStore`, `DefinitionDraft`, `DefinitionRecord`, `DefinitionKind` (Task 2).
- Produces: `public sealed class DefinitionPublisher(IDefinitionStore store, ShokuninDefinitionLoader workflowLoader, StatechartLoader statechartLoader)` with `public Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)`. Tasks 6 and 7 both call it.

- [ ] **Step 1: Write the fake store**

Create `service/tests/Shokunin.IntegrationTests/Fakes/FakeDefinitionStore.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.IntegrationTests.Fakes;

/// <summary>An in-memory IDefinitionStore for the DefinitionPublisher unit tests, which are about
/// validation and delegation, not about storage. The real arbitration behavior is proven against real
/// backends by DefinitionStoreContractTests; this fake deliberately does NOT try to reproduce it.</summary>
public sealed class FakeDefinitionStore : IDefinitionStore
{
    private readonly List<DefinitionRecord> _records = new();

    public int PublishCallCount { get; private set; }

    public Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        PublishCallCount++;

        var latest = _records.Where(r => r.Id == draft.Id).OrderByDescending(r => r.Version).FirstOrDefault();
        var hash = DefinitionContentHash.Of(draft.Text);

        if (latest is not null && latest.Kind == draft.Kind && latest.ContentHash == hash)
        {
            return Task.FromResult(Result<PublishOutcome>.Success(new PublishOutcome(latest, Created: false)));
        }

        var record = new DefinitionRecord(
            draft.Id,
            (latest?.Version ?? 0) + 1,
            draft.Kind,
            draft.Text,
            hash,
            DefinitionStatus.Active,
            DateTime.UtcNow,
            draft.CreatedBy);

        _records.Add(record);
        return Task.FromResult(Result<PublishOutcome>.Success(new PublishOutcome(record, Created: true)));
    }

    public Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DefinitionSummary>>(_records
            .Where(r => query.Kind is null || r.Kind == query.Kind)
            .Where(r => query.IncludeDeprecated || r.Status == DefinitionStatus.Active)
            .GroupBy(r => r.Id)
            .Select(g => g.OrderByDescending(r => r.Version).First())
            .Select(r => new DefinitionSummary(
                r.Id, r.Version, r.Kind, r.ContentHash, r.Status, r.CreatedUtc, r.CreatedBy))
            .ToList());

    public Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        var record = _records
            .Where(r => r.Id == id && r.Status == DefinitionStatus.Active)
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();

        return Task.FromResult(record is null
            ? Result<DefinitionRecord>.Failure(Error.NotFound($"definition {id} not found"))
            : Result<DefinitionRecord>.Success(record));
    }

    public Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        var record = _records.FirstOrDefault(r => r.Id == id && r.Version == version);

        return Task.FromResult(record is null
            ? Result<DefinitionRecord>.Failure(Error.NotFound($"definition {id} version {version} not found"))
            : Result<DefinitionRecord>.Success(record));
    }

    public Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        var index = _records.FindIndex(r => r.Id == id && r.Version == version);
        if (index < 0)
        {
            return Task.FromResult(Result<Unit>.Failure(
                Error.NotFound($"definition {id} version {version} not found")));
        }

        _records[index] = _records[index] with { Status = DefinitionStatus.Deprecated };
        return Task.FromResult(Result<Unit>.Success(Unit.Value));
    }
}
```

- [ ] **Step 2: Write the failing publisher tests**

Create `service/tests/Shokunin.IntegrationTests/DefinitionPublisherTests.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.IntegrationTests.Fakes;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>DefinitionPublisher validates through the REAL loaders, so a definition that cannot load
/// never enters the store and a successful GET always returns something loadable. These facts prove
/// the rejection path, the idempotent path, and the increment path without a database.</summary>
public class DefinitionPublisherTests
{
    private const string ValidStatechart = """
        {
          "entityType": "ticket",
          "initial": "open",
          "states": { "open": { "on": {} } }
        }
        """;

    private static DefinitionPublisher NewPublisher(FakeDefinitionStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new()));
        services.AddSingleton<ShokuninDefinitionLoader>();
        var provider = services.BuildServiceProvider();

        return new DefinitionPublisher(
            store,
            provider.GetRequiredService<ShokuninDefinitionLoader>(),
            new StatechartLoader());
    }

    [Fact]
    public async Task Unloadable_statechart_is_rejected_as_a_validation_error_and_never_stored()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("broken", DefinitionKind.Statechart, "{ not json", "user:pm"),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
        store.PublishCallCount.Should().Be(0, "an unloadable definition must never reach the store");
    }

    [Fact]
    public async Task Statechart_targeting_an_undeclared_state_is_rejected_with_the_loader_message()
    {
        const string danglingTarget = """
            {
              "entityType": "ticket",
              "initial": "open",
              "states": { "open": { "on": { "close": [ { "to": "closed" } ] } } }
            }
            """;

        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("dangling", DefinitionKind.Statechart, danglingTarget, null),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
        result.Error.Message.Should().Contain("closed", "the loader's own message is what tells the caller what is wrong");
    }

    [Fact]
    public async Task First_publish_of_a_loadable_definition_gets_version_1()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, ValidStatechart, "user:pm"),
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Created.Should().BeTrue();
        result.Value.Record.Version.Should().Be(1);
        result.Value.Record.Status.Should().Be(DefinitionStatus.Active);
        result.Value.Record.CreatedBy.Should().Be("user:pm");
    }

    [Fact]
    public async Task Republishing_identical_content_returns_the_existing_version()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);
        var draft = new DefinitionDraft("ticket", DefinitionKind.Statechart, ValidStatechart, "user:pm");

        await publisher.Publish(draft, CancellationToken.None);
        var second = await publisher.Publish(draft, CancellationToken.None);

        second.IsSuccess.Should().BeTrue();
        second.Value!.Created.Should().BeFalse("identical content creates nothing");
        second.Value.Record.Version.Should().Be(1, "identical content must not mint a version on every boot");
    }

    [Fact]
    public async Task Publishing_changed_content_increments_the_version()
    {
        const string changed = """
            {
              "entityType": "ticket",
              "initial": "open",
              "states": { "open": { "on": {} }, "closed": { "on": {} } }
            }
            """;

        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        await publisher.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, ValidStatechart, null),
            CancellationToken.None);
        var second = await publisher.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, changed, null),
            CancellationToken.None);

        second.Value!.Created.Should().BeTrue();
        second.Value.Record.Version.Should().Be(2);
    }

    [Fact]
    public async Task An_empty_id_is_rejected_before_the_loader_runs()
    {
        var store = new FakeDefinitionStore();
        var publisher = NewPublisher(store);

        var result = await publisher.Publish(
            new DefinitionDraft("", DefinitionKind.Statechart, ValidStatechart, null),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.Validation);
    }
}
```

- [ ] **Step 3: Run them to verify they fail**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~DefinitionPublisherTests -maxcpucount:1`
- Expected: FAIL to compile — `DefinitionPublisher` does not exist.

If `NewPublisher`'s `ShokuninDefinitionLoader` registration does not resolve, copy the exact singleton set from `service/src/Shokunin.Modules.Workflows/WorkflowsModule.cs`, which is the canonical host-integration contract for that loader, and adjust the `using` directives to match.

- [ ] **Step 4: Write the publisher**

Create `service/src/Shokunin.Modules.Definitions/Domain/DefinitionPublisher.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Loading;

namespace Shokunin.Modules.Definitions.Domain;

/// <summary>
/// Validates a draft through the real engine loader for its kind, then hands it to the store. A
/// definition that cannot load never enters the catalog, so a successful GET always returns something
/// loadable — the alternative pushes the failure into Slice 2's runtime, where it surfaces as a
/// dispatch fault instead of a 400 at the moment someone published it.
/// </summary>
/// <remarks>
/// <para>
/// A domain service rather than logic inlined into the POST endpoint, because it has two callers: the
/// endpoint and the Workflows module's startup seeder. One caller would not justify the type.
/// </para>
/// <para>
/// It lives in Domain/ because this module has no Application/ layer and does not grow one to hold a
/// single class. Referencing the engine loaders from Domain/ is legal: the layer map forbids
/// *.Domain reaching *.Application, *.Transport, and *.Infrastructure, and an engine assembly is none
/// of those.
/// </para>
/// <para>
/// The catch is broad on purpose, and narrow in scope: it wraps ONE call, the loader's, whose entire
/// contract is "throw on anything wrong with this JSON". ShokuninDefinitionLoader and StatechartLoader
/// each throw more than one exception type (StatechartLoadException, JsonException from a malformed
/// document, ArgumentException from an empty one, and whatever NJsonSchema surfaces from a bad
/// dataSchema), and enumerating them here would go stale the first time a loader gained a new
/// validation. Every one of them means the same thing to a caller: this definition is not valid.
/// </para>
/// </remarks>
public sealed class DefinitionPublisher(
    IDefinitionStore store,
    ShokuninDefinitionLoader workflowLoader,
    StatechartLoader statechartLoader)
{
    public Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(draft.Id))
        {
            return Task.FromResult(Result<PublishOutcome>.Failure(
                Error.Validation("definition id must be a non-empty string")));
        }

        if (string.IsNullOrWhiteSpace(draft.Text))
        {
            return Task.FromResult(Result<PublishOutcome>.Failure(
                Error.Validation("definition text must be a non-empty string")));
        }

        try
        {
            switch (draft.Kind)
            {
                case DefinitionKind.Workflow:
                    workflowLoader.Load(draft.Text);
                    break;
                case DefinitionKind.Statechart:
                    statechartLoader.Load(draft.Text);
                    break;
                default:
                    return Task.FromResult(Result<PublishOutcome>.Failure(
                        Error.Validation($"unknown definition kind '{draft.Kind}'")));
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult(Result<PublishOutcome>.Failure(
                Error.Validation($"definition did not load: {ex.Message}")));
        }

        return store.Publish(draft, ct);
    }
}
```

- [ ] **Step 5: Run the tests to verify they pass**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~DefinitionPublisherTests -maxcpucount:1`
- Expected: PASS, six facts.

- [ ] **Step 6: Commit**

```bash
git add service/src/Shokunin.Modules.Definitions/Domain/DefinitionPublisher.cs service/tests/Shokunin.IntegrationTests/Fakes/FakeDefinitionStore.cs service/tests/Shokunin.IntegrationTests/DefinitionPublisherTests.cs
git commit -m "feat(definitions): publish validates through the real engine loaders"
```

---

## Task 4: Postgres persistence, the contract suite, and the arbitrating index

The store that arbitrates version assignment. Two concurrent publishes for the same id both compute `max + 1`; a check-then-act guard in a caller races by construction, so the write itself is the arbiter — it either succeeds or violates the composite key, and a violation triggers a bounded recompute-and-retry. This task also writes the shared contract suite that Task 5's Mongo subclass reruns unchanged, because "both providers behave identically" is a claim that needs one suite and two subclasses, not two suites.

The spec says "a unique index on `(id, version)`". This task implements it as a composite **primary key** on `(Id, Version)`, which is the same constraint in a stronger form: Postgres backs a composite primary key with a unique index, so the arbitration is identical, and the alternative — a surrogate key plus a separate unique index — would need a surrogate the domain does not mint, which `SK0007` exists to forbid. Record the choice in Task 9's ADR.

**Files:**
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Shokunin.Modules.Definitions.Persistence.Postgres.csproj`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDbContext.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/PgDefinitionStore.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDesignTimeFactory.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsPostgresRegistration.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Migrations/*` (generated)
- Create: `service/tests/Shokunin.IntegrationTests/DefinitionStoreContractTests.cs`
- Create: `service/tests/Shokunin.IntegrationTests/PostgresDefinitionStoreTests.cs`
- Create: `service/tests/Shokunin.IntegrationTests/DefinitionsModelDriftTests.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`
- Modify: `Shokunin.sln`

**Interfaces:**
- Consumes: `IDefinitionStore`, the domain records, `DefinitionContentHash` (Task 2); `EfModelDriftGate` (Task 1); `NpgsqlUniqueViolationClassifier`, `EfSchemaInitializer<T>`, `ISchemaInitializer` (existing).
- Produces: `DefinitionsDbContext` (with `DbSet<DefinitionRow> Definitions`), `DefinitionRow`, `static class DefinitionsSchema { HistoryTable, MigrationsAssembly, ProbeTable }`, `public sealed class PgDefinitionStore(DefinitionsDbContext db) : IDefinitionStore`, `DefinitionsPostgresRegistration.AddDefinitionsPostgresPersistence(this IServiceCollection, string connectionString)`, and `public abstract class DefinitionStoreContractTests`. Tasks 5, 6, and 7 consume these.

- [ ] **Step 1: Create the persistence project and wire it up**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Shokunin.Modules.Definitions.Persistence.Postgres.csproj`, mirroring the Workflows Postgres adapter:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <ItemGroup>
    <PackageReference Include="Microsoft.EntityFrameworkCore" />
    <PackageReference Include="Microsoft.EntityFrameworkCore.Design">
      <PrivateAssets>all</PrivateAssets>
      <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
    </PackageReference>
    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\Shokunin.Modules.Definitions\Shokunin.Modules.Definitions.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.Abstractions\Shokunin.Persistence.Abstractions.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.EntityFramework\Shokunin.Persistence.EntityFramework.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.Postgres\Shokunin.Persistence.Postgres.csproj" />
  </ItemGroup>

</Project>
```

This assembly must contain no `IModule` type: `ModuleDiscovery` loads and scans every `Shokunin.Modules.*` assembly in the process, so an `IModule` here would register a second backend into any host that references it.

```bash
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Definitions.Persistence.Postgres/Shokunin.Modules.Definitions.Persistence.Postgres.csproj
```

Add to the `ProjectReference` `ItemGroup` in `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`:

```xml
    <ProjectReference Include="..\..\src\Shokunin.Modules.Definitions.Persistence.Postgres\Shokunin.Modules.Definitions.Persistence.Postgres.csproj" />
```

- [ ] **Step 2: Write the shared contract suite (failing)**

Create `service/tests/Shokunin.IntegrationTests/DefinitionStoreContractTests.cs`:

```csharp
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The behavior every IDefinitionStore implementation must satisfy (ADR-0021's "one shared store
/// contract test... run against real servers"). Each subclass supplies a store bound to its own real
/// backend; the facts below are identical for both, which is the whole point.
/// </summary>
/// <remarks>
/// NewStore() must return a store over a FRESH, EMPTY catalog on every call. NewStoreOnSameData()
/// must return a SECOND store over the SAME data as the most recent NewStore() call — the concurrent
/// publish fact needs two independent connections/contexts pointed at one catalog, because two
/// operations on one EF context are not concurrent in any meaningful sense.
/// </remarks>
public abstract class DefinitionStoreContractTests
{
    protected abstract IDefinitionStore NewStore();

    protected abstract IDefinitionStore NewStoreOnSameData();

    private const string TextA = "{\"entityType\":\"ticket\",\"initial\":\"open\"}";
    private const string TextB = "{\"entityType\":\"ticket\",\"initial\":\"triage\"}";

    private static DefinitionDraft Draft(string id, string text, DefinitionKind kind = DefinitionKind.Statechart) =>
        new(id, kind, text, "user:pm");

    [Fact]
    public async Task First_publish_gets_version_1_and_is_active()
    {
        var store = NewStore();

        var result = await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Created.Should().BeTrue();
        result.Value.Record.Version.Should().Be(1);
        result.Value.Record.Status.Should().Be(DefinitionStatus.Active);
        result.Value.Record.ContentHash.Should().Be(DefinitionContentHash.Of(TextA));
        result.Value.Record.CreatedBy.Should().Be("user:pm");
    }

    [Fact]
    public async Task Publishing_identical_content_returns_the_existing_version_and_writes_nothing()
    {
        var store = NewStore();

        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        var second = await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        second.Value!.Created.Should().BeFalse("identical content creates nothing");
        second.Value.Record.Version.Should().Be(1);
        (await store.List(new DefinitionQuery(null, false), CancellationToken.None))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task Publishing_changed_content_increments_the_version_and_leaves_the_old_text_intact()
    {
        var store = NewStore();

        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        var second = await store.Publish(Draft("ticket", TextB), CancellationToken.None);

        second.Value!.Created.Should().BeTrue();
        second.Value.Record.Version.Should().Be(2);

        var pinned = await store.Get("ticket", 1, CancellationToken.None);
        pinned.Value!.Text.Should().Be(TextA, "an entity pinned to version 1 keeps running version 1's text");
    }

    [Fact]
    public async Task Concurrent_publishes_of_different_content_are_arbitrated_into_distinct_versions()
    {
        // The reason the unique (id, version) constraint exists. Both callers compute the same next
        // version from the same read; the WRITE decides which one gets it, and the loser recomputes.
        // A check-then-act pre-check would let both write version 1.
        var first = NewStore();
        var second = NewStoreOnSameData();

        var results = await Task.WhenAll(
            first.Publish(Draft("ticket", TextA), CancellationToken.None),
            second.Publish(Draft("ticket", TextB), CancellationToken.None));

        results.Should().OnlyContain(r => r.IsSuccess);
        results.Select(r => r.Value!.Record.Version).Should().BeEquivalentTo(new[] { 1, 2 });
    }

    [Fact]
    public async Task Latest_returns_the_newest_active_version()
    {
        var store = NewStore();

        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("ticket", TextB), CancellationToken.None);

        (await store.Latest("ticket", CancellationToken.None)).Value!.Version.Should().Be(2);
    }

    [Fact]
    public async Task Latest_of_an_unknown_id_is_NotFound()
    {
        var result = await NewStore().Latest("nothing-here", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Get_of_an_unknown_version_is_NotFound()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        var result = await store.Get("ticket", 7, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task A_deprecated_version_stays_readable_forever()
    {
        // A hard delete would strand every entity pinned to this version and fail at dispatch time,
        // far from the delete that caused it. So deprecation hides, and never removes.
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        (await store.Deprecate("ticket", 1, CancellationToken.None)).IsSuccess.Should().BeTrue();

        var read = await store.Get("ticket", 1, CancellationToken.None);
        read.IsSuccess.Should().BeTrue();
        read.Value!.Status.Should().Be(DefinitionStatus.Deprecated);
        read.Value.Text.Should().Be(TextA);
    }

    [Fact]
    public async Task Deprecate_is_idempotent()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        await store.Deprecate("ticket", 1, CancellationToken.None);
        var again = await store.Deprecate("ticket", 1, CancellationToken.None);

        again.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Deprecate_of_an_unknown_version_is_NotFound()
    {
        var result = await NewStore().Deprecate("ticket", 1, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task List_hides_deprecated_versions_unless_asked()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Deprecate("ticket", 1, CancellationToken.None);

        (await store.List(new DefinitionQuery(null, false), CancellationToken.None))
            .Should().BeEmpty();
        (await store.List(new DefinitionQuery(null, true), CancellationToken.None))
            .Should().ContainSingle().Which.Status.Should().Be(DefinitionStatus.Deprecated);
    }

    [Fact]
    public async Task List_returns_one_row_per_id_at_its_latest_version()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("ticket", TextB), CancellationToken.None);
        await store.Publish(Draft("incident", TextA), CancellationToken.None);

        var listed = await store.List(new DefinitionQuery(null, false), CancellationToken.None);

        listed.Should().HaveCount(2);
        listed.Single(s => s.Id == "ticket").Version.Should().Be(2);
        listed.Single(s => s.Id == "incident").Version.Should().Be(1);
    }

    [Fact]
    public async Task List_filters_by_kind()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("some-workflow", TextA, DefinitionKind.Workflow), CancellationToken.None);

        var listed = await store.List(new DefinitionQuery(DefinitionKind.Workflow, false), CancellationToken.None);

        listed.Should().ContainSingle().Which.Id.Should().Be("some-workflow");
    }
}
```

The store never validates text, so `TextA` and `TextB` do not need to be loadable definitions here — validation is `DefinitionPublisher`'s job and is already proven in Task 3.

- [ ] **Step 3: Write the Postgres subclass (failing)**

Create `service/tests/Shokunin.IntegrationTests/PostgresDefinitionStoreTests.cs`:

```csharp
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared DefinitionStoreContractTests suite against PgDefinitionStore on a real
/// Postgres container. Each NewStore() truncates the table on the class-shared container, so the facts
/// never see another fact's rows; NewStoreOnSameData() returns a second context over that same
/// truncated table, which is what makes the concurrent-publish fact genuinely concurrent.</summary>
public class PostgresDefinitionStoreTests : DefinitionStoreContractTests, IClassFixture<TriagePostgresFixture>
{
    private readonly TriagePostgresFixture _pg;

    public PostgresDefinitionStoreTests(TriagePostgresFixture pg) => _pg = pg;

    protected override IDefinitionStore NewStore()
    {
        var db = NewContext();
        db.Database.ExecuteSqlRaw("TRUNCATE TABLE definitions");
        return new PgDefinitionStore(db);
    }

    protected override IDefinitionStore NewStoreOnSameData() => new PgDefinitionStore(NewContext());

    private DefinitionsDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<DefinitionsDbContext>()
            .UseNpgsql(_pg.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
            })
            .Options;
        var db = new DefinitionsDbContext(options);
        new EfSchemaInitializer<DefinitionsDbContext>(db, DefinitionsSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
```

- [ ] **Step 4: Run to verify it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~PostgresDefinitionStoreTests -maxcpucount:1`
- Expected: FAIL to compile — `DefinitionsDbContext`, `DefinitionsSchema`, and `PgDefinitionStore` do not exist.

- [ ] **Step 5: Write the context and row**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDbContext.cs`:

```csharp
using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>
/// The catalog's own EF context, against the SAME physical database every other context uses
/// (ADR-0021's one store for all data). Its own migrations and its own history table: two contexts
/// sharing one history table would each read the other's rows as their own and skip real migrations
/// (ADR-0029).
/// </summary>
public class DefinitionsDbContext(DbContextOptions<DefinitionsDbContext> options) : DbContext(options)
{
    public DbSet<DefinitionRow> Definitions => Set<DefinitionRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DefinitionRow>(b =>
        {
            b.ToTable("definitions");

            // The composite key IS the concurrency arbiter, not a modeling nicety. Postgres backs a
            // composite primary key with a unique index, so two concurrent publishes that both
            // compute the same next version cannot both land: one write wins and the other raises
            // SQLSTATE 23505, which PgDefinitionStore catches and recomputes from. A surrogate key
            // plus a separate unique index would arbitrate identically and would need a surrogate the
            // domain does not mint, which SK0007 exists to forbid.
            b.HasKey(r => new { r.Id, r.Version });

            b.Property(r => r.Id).HasMaxLength(200).IsRequired();
            b.Property(r => r.Version).IsRequired();
            b.Property(r => r.Kind).HasMaxLength(40).IsRequired();
            b.Property(r => r.Text).IsRequired();
            b.Property(r => r.ContentHash).HasMaxLength(64).IsRequired();
            b.Property(r => r.Status).HasMaxLength(40).IsRequired();
            b.Property(r => r.CreatedUtc).IsRequired();
            b.Property(r => r.CreatedBy).HasMaxLength(200);
        });
    }
}

/// <summary>
/// EF row shape for a catalog entry. A distinct mapped type rather than the domain record itself, so
/// this context owns its persistence shape independently of the port's DTO and a domain rename fails
/// loudly here instead of silently orphaning stored rows (ADR-0029). Kind and Status are stored as
/// their enum NAMES, never their ordinals: an ordinal makes reordering an enum a silent data
/// corruption, and the roadmap's numeric-enum item is about routing, not about storage.
/// </summary>
public class DefinitionRow
{
    public string Id { get; set; } = string.Empty;
    public int Version { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>Migration coordinates every call site must agree on. See TriageSchema for why these are
/// constants rather than literals repeated at each call site.</summary>
public static class DefinitionsSchema
{
    public const string HistoryTable = "__ef_history_definitions";
    public const string MigrationsAssembly = "Shokunin.Modules.Definitions.Persistence.Postgres";
    public const string ProbeTable = "definitions";
}
```

- [ ] **Step 6: Write the store**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/PgDefinitionStore.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Postgres;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>
/// The Postgres half of the catalog. Version assignment is arbitrated by the composite (Id, Version)
/// key rather than by a pre-check: two concurrent publishes both read the same latest version and both
/// try to write max + 1, and the one that loses the race recomputes and retries.
/// </summary>
/// <remarks>
/// <para>
/// Public rather than internal: the contract-test subclass lives in a separate test assembly and
/// constructs this type directly against a fixture-provided context, without going through DI — the
/// same reason PgTriageDecisionStore is public.
/// </para>
/// <para>
/// The retry budget is three attempts, not unbounded. Under a genuine pile-up, an unbounded loop turns
/// a contention problem into a hang; three attempts absorb realistic concurrency and then say Conflict,
/// which a caller can retry deliberately.
/// </para>
/// <para>
/// Reads use AsNoTracking and the failed row is detached before retrying. Without both, EF's identity
/// map hands back the stale row it already tracks and the second attempt re-sends the same rejected
/// INSERT, which turns the retry into three identical failures.
/// </para>
/// </remarks>
public sealed class PgDefinitionStore(DefinitionsDbContext db) : IDefinitionStore
{
    private const int PublishAttempts = 3;

    private static readonly NpgsqlUniqueViolationClassifier Violations = new();

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var hash = DefinitionContentHash.Of(draft.Text);
        var kind = draft.Kind.ToString();

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            var latest = await db.Definitions
                .AsNoTracking()
                .Where(r => r.Id == draft.Id)
                .OrderByDescending(r => r.Version)
                .FirstOrDefaultAsync(ct);

            if (latest is not null && latest.Kind == kind && latest.ContentHash == hash)
            {
                return new PublishOutcome(ToRecord(latest), Created: false);
            }

            var row = new DefinitionRow
            {
                Id = draft.Id,
                Version = (latest?.Version ?? 0) + 1,
                Kind = kind,
                Text = draft.Text,
                ContentHash = hash,
                Status = DefinitionStatus.Active.ToString(),
                CreatedUtc = DateTime.UtcNow,
                CreatedBy = draft.CreatedBy,
            };

            db.Definitions.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
                return new PublishOutcome(ToRecord(row), Created: true);
            }
            catch (Exception ex) when (Violations.IsUniqueViolation(ex))
            {
                db.Entry(row).State = EntityState.Detached;
            }
        }

        return Error.Conflict(
            $"definition {draft.Id} could not be versioned after {PublishAttempts} attempts under concurrent publishes");
    }

    public async Task<IReadOnlyList<DefinitionSummary>> List(DefinitionQuery query, CancellationToken ct)
    {
        var kind = query.Kind?.ToString();
        var active = DefinitionStatus.Active.ToString();

        // Filtered in SQL, collapsed to one row per id in memory. "Latest per group" has no reliably
        // translatable LINQ shape on EF Core 8, and the catalog is deliberately small enough that a
        // second round trip or a raw window function would buy nothing. Paging arrives in Slice 4.
        var rows = await db.Definitions
            .AsNoTracking()
            .Where(r => kind == null || r.Kind == kind)
            .Where(r => query.IncludeDeprecated || r.Status == active)
            .ToListAsync(ct);

        return rows
            .GroupBy(r => r.Id)
            .Select(g => g.OrderByDescending(r => r.Version).First())
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .Select(ToSummary)
            .ToList();
    }

    public async Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        var active = DefinitionStatus.Active.ToString();
        var row = await db.Definitions
            .AsNoTracking()
            .Where(r => r.Id == id && r.Status == active)
            .OrderByDescending(r => r.Version)
            .FirstOrDefaultAsync(ct);

        return row is null ? Error.NotFound($"definition {id} not found") : ToRecord(row);
    }

    public async Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        var row = await db.Definitions
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id && r.Version == version, ct);

        return row is null ? Error.NotFound($"definition {id} version {version} not found") : ToRecord(row);
    }

    public async Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        var row = await db.Definitions.FirstOrDefaultAsync(r => r.Id == id && r.Version == version, ct);
        if (row is null)
        {
            return Error.NotFound($"definition {id} version {version} not found");
        }

        row.Status = DefinitionStatus.Deprecated.ToString();
        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }

    private static DefinitionRecord ToRecord(DefinitionRow r) => new(
        r.Id,
        r.Version,
        Enum.Parse<DefinitionKind>(r.Kind),
        r.Text,
        r.ContentHash,
        Enum.Parse<DefinitionStatus>(r.Status),
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.CreatedBy);

    private static DefinitionSummary ToSummary(DefinitionRow r) => new(
        r.Id,
        r.Version,
        Enum.Parse<DefinitionKind>(r.Kind),
        r.ContentHash,
        Enum.Parse<DefinitionStatus>(r.Status),
        DateTime.SpecifyKind(r.CreatedUtc, DateTimeKind.Utc),
        r.CreatedBy);
}
```

- [ ] **Step 7: Write the design-time factory and the registration**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsDesignTimeFactory.cs`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>Lets "dotnet ef migrations add" construct DefinitionsDbContext outside a host. The
/// connection string is design-time only and is never opened during "migrations add".</summary>
public sealed class DefinitionsDesignTimeFactory : IDesignTimeDbContextFactory<DefinitionsDbContext>
{
    public DefinitionsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<DefinitionsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_design_time;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
                })
            .Options);
}
```

Create `service/src/Shokunin.Modules.Definitions.Persistence.Postgres/DefinitionsPostgresRegistration.cs`:

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.Postgres;

namespace Shokunin.Modules.Definitions.Persistence.Postgres;

/// <summary>
/// The Postgres half of the catalog's module-store split (ADR-0021, ADR-0029): registers the catalog's
/// own DefinitionsDbContext against the SAME physical database the EF/Postgres adapter points its own
/// context at, plus PgDefinitionStore and this context's ISchemaInitializer. Called explicitly from the
/// composition root, never through an auto-discovered IModule.
/// </summary>
public static class DefinitionsPostgresRegistration
{
    public static IServiceCollection AddDefinitionsPostgresPersistence(
        this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<DefinitionsDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
            npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
        }));

        services.AddScoped<ISchemaInitializer>(sp =>
            new EfSchemaInitializer<DefinitionsDbContext>(
                sp.GetRequiredService<DefinitionsDbContext>(), DefinitionsSchema.ProbeTable));

        services.AddScoped<IDefinitionStore, PgDefinitionStore>();
        return services;
    }
}
```

- [ ] **Step 8: Generate the migration**

A model edit without a migration produces nothing on any database that already exists, and nothing in CI can catch it on EF Core 8.

```bash
dotnet ef migrations add InitialCreate --project service/src/Shokunin.Modules.Definitions.Persistence.Postgres
```

Confirm three files appeared under that project's `Migrations/` directory, including a `DefinitionsDbContextModelSnapshot.cs`.

- [ ] **Step 9: Add the model-drift fact for the new context**

Create `service/tests/Shokunin.IntegrationTests/DefinitionsModelDriftTests.cs`:

```csharp
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The model-drift gate on the catalog's own context — the one this slice's correctness
/// actually rests on. The composite (Id, Version) key is the concurrency arbiter, and a key or index
/// that drifts out of the migration is exactly the kind of change EF emits no SQL for.</summary>
public class DefinitionsModelDriftTests
{
    [Fact]
    public void DefinitionsDbContext_model_matches_its_migration_snapshot()
    {
        var options = new DbContextOptionsBuilder<DefinitionsDbContext>()
            .UseNpgsql(
                "Host=localhost;Database=shokunin_model_drift;Username=postgres;Password=postgres",
                npgsql =>
                {
                    npgsql.MigrationsAssembly(DefinitionsSchema.MigrationsAssembly);
                    npgsql.MigrationsHistoryTable(DefinitionsSchema.HistoryTable);
                })
            .Options;

        using var db = new DefinitionsDbContext(options);

        var pending = EfModelDriftGate.PendingModelChanges(db);

        pending.Should().BeEmpty(EfModelDriftGate.Describe(pending));
    }
}
```

- [ ] **Step 10: Run the whole Postgres set to verify it passes**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter "FullyQualifiedName~PostgresDefinitionStoreTests|FullyQualifiedName~DefinitionsModelDriftTests" -maxcpucount:1`
- Expected: PASS — thirteen contract facts plus the drift fact. Requires Docker running for Testcontainers.

If `Concurrent_publishes_of_different_content_are_arbitrated_into_distinct_versions` fails with a raw `DbUpdateException` escaping, the classifier did not match: log `ex.GetType().FullName` and the inner exception's `SqlState` and confirm it is `23505` before touching the retry loop.

- [ ] **Step 11: Commit**

```bash
git add service/src/Shokunin.Modules.Definitions.Persistence.Postgres service/tests/Shokunin.IntegrationTests Shokunin.sln
git commit -m "feat(definitions): postgres catalog store arbitrated by a composite key"
```

---

## Task 5: Mongo persistence

The same store against a second real backend, running the same contract suite unchanged. Mongo needs a duplicate-key classifier that does not exist in this repo yet — the Postgres side has `NpgsqlUniqueViolationClassifier`, and the Mongo adapter has never needed the equivalent because `MongoEntityStore` relies on `_id` uniqueness surfacing differently.

**Files:**
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/Shokunin.Modules.Definitions.Persistence.Mongo.csproj`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/DefinitionDocument.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDuplicateKeyClassifier.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDefinitionStore.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDefinitionsSchemaInitializer.cs`
- Create: `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/DefinitionsMongoRegistration.cs`
- Create: `service/tests/Shokunin.IntegrationTests/MongoDefinitionStoreTests.cs`
- Modify: `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`
- Modify: `Shokunin.sln`

**Interfaces:**
- Consumes: `IDefinitionStore`, the domain records (Task 2); `DefinitionStoreContractTests` (Task 4); `ISchemaInitializer`, `TriageMongoFixture` (existing).
- Produces: `public sealed class MongoDefinitionStore(IMongoDatabase database) : IDefinitionStore`, `MongoDefinitionsSchemaInitializer(IMongoDatabase)`, `DefinitionsMongoRegistration.AddDefinitionsMongoPersistence(this IServiceCollection)`.

- [ ] **Step 1: Create the project and wire it up**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/Shokunin.Modules.Definitions.Persistence.Mongo.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <ItemGroup>
    <PackageReference Include="MongoDB.Driver" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\Shokunin.Modules.Definitions\Shokunin.Modules.Definitions.csproj" />
    <ProjectReference Include="..\..\..\engine\src\Shokunin.Persistence.Abstractions\Shokunin.Persistence.Abstractions.csproj" />
  </ItemGroup>

</Project>
```

```bash
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Definitions.Persistence.Mongo/Shokunin.Modules.Definitions.Persistence.Mongo.csproj
```

Add to the `ProjectReference` `ItemGroup` in `service/tests/Shokunin.IntegrationTests/Shokunin.IntegrationTests.csproj`:

```xml
    <ProjectReference Include="..\..\src\Shokunin.Modules.Definitions.Persistence.Mongo\Shokunin.Modules.Definitions.Persistence.Mongo.csproj" />
```

- [ ] **Step 2: Write the Mongo subclass of the contract suite (failing)**

Create `service/tests/Shokunin.IntegrationTests/MongoDefinitionStoreTests.cs`:

```csharp
using System;
using System.Threading;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared DefinitionStoreContractTests suite against MongoDefinitionStore on a real
/// ephemeral mongod. Each NewStore() gets a uniquely-named database; NewStoreOnSameData() returns a
/// second store over that same database, which is what makes the concurrent-publish fact concurrent.
/// The schema initializer runs on every NewStore() because the unique index IS the arbiter — without
/// it the concurrency fact would pass by accident on an unconstrained collection.</summary>
public class MongoDefinitionStoreTests : DefinitionStoreContractTests, IClassFixture<TriageMongoFixture>
{
    private readonly TriageMongoFixture _mongo;
    private IMongoDatabase? _current;

    public MongoDefinitionStoreTests(TriageMongoFixture mongo) => _mongo = mongo;

    protected override IDefinitionStore NewStore()
    {
        var client = new MongoClient(_mongo.ConnectionString);
        _current = client.GetDatabase($"shokunin_definitions_{Guid.NewGuid():N}");
        new MongoDefinitionsSchemaInitializer(_current).Initialize(CancellationToken.None)
            .GetAwaiter().GetResult();
        return new MongoDefinitionStore(_current);
    }

    protected override IDefinitionStore NewStoreOnSameData()
    {
        if (_current is null)
        {
            throw new InvalidOperationException("NewStore must be called before NewStoreOnSameData.");
        }

        return new MongoDefinitionStore(new MongoClient(_mongo.ConnectionString)
            .GetDatabase(_current.DatabaseNamespace.DatabaseName));
    }
}
```

- [ ] **Step 3: Run to verify it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~MongoDefinitionStoreTests -maxcpucount:1`
- Expected: FAIL to compile — `MongoDefinitionStore` and `MongoDefinitionsSchemaInitializer` do not exist.

- [ ] **Step 4: Write the document, the classifier, and the index initializer**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/DefinitionDocument.cs`:

```csharp
using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The stored shape of a catalog entry, kept distinct from the domain record the same way
/// PgDefinitionStore's DefinitionRow is (ADR-0029). Element names are explicit rather than
/// driver-inferred: without them the domain type IS the persistence schema, and renaming a property
/// silently orphans every stored document instead of failing.
/// </summary>
/// <remarks>
/// The _id is a domain-minted composite string, "{definitionId}@{version}", never an ObjectId —
/// SK0007 fails the build on a member typed MongoDB.Bson.ObjectId, and identity here genuinely
/// belongs to the domain: a definition version's identity IS its id and its version.
/// </remarks>
public sealed class DefinitionDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("definitionId")]
    public string DefinitionId { get; set; } = string.Empty;

    [BsonElement("version")]
    public int Version { get; set; }

    [BsonElement("kind")]
    public string Kind { get; set; } = string.Empty;

    [BsonElement("text")]
    public string Text { get; set; } = string.Empty;

    [BsonElement("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [BsonElement("status")]
    public string Status { get; set; } = string.Empty;

    [BsonElement("createdUtc")]
    public DateTime CreatedUtc { get; set; }

    [BsonElement("createdBy")]
    public string? CreatedBy { get; set; }

    public static string KeyFor(string definitionId, int version) => $"{definitionId}@{version}";
}
```

Create `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDuplicateKeyClassifier.cs`:

```csharp
using System;
using System.Linq;
using MongoDB.Driver;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo counterpart to NpgsqlUniqueViolationClassifier: a duplicate-key rejection is server error
/// 11000, surfaced by the driver as MongoWriteException on a single insert and as
/// MongoBulkWriteException when the insert was batched. Both are matched, because a store that only
/// handles the single-insert shape silently stops retrying the moment a caller batches.
/// </summary>
public static class MongoDuplicateKeyClassifier
{
    private const int DuplicateKey = 11000;

    public static bool IsDuplicateKey(Exception ex) => ex switch
    {
        MongoWriteException write => write.WriteError?.Code == DuplicateKey,
        MongoBulkWriteException bulk => bulk.WriteErrors.Any(e => e.Code == DuplicateKey),
        _ => false,
    };
}
```

Create `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDefinitionsSchemaInitializer.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// Ensures the catalog's indexes. Mongo has no tables to create — collections appear on first write —
/// so index creation is the whole of "make the store ready" here (ADR-0029).
/// </summary>
/// <remarks>
/// The unique (definitionId, version) index is not a query optimization, it is the concurrency
/// arbiter: two publishes that both compute the same next version cannot both land, and the loser gets
/// error 11000 and recomputes. Declared explicitly rather than leaning on _id's implicit uniqueness,
/// so the constraint the design depends on is greppable rather than emergent.
///
/// No distributed lock, deliberately: createIndexes is idempotent and serialized server-side.
/// </remarks>
public sealed class MongoDefinitionsSchemaInitializer(IMongoDatabase database) : ISchemaInitializer
{
    public Task Initialize(CancellationToken ct) =>
        database.GetCollection<DefinitionDocument>("definitions").Indexes.CreateOneAsync(
            new CreateIndexModel<DefinitionDocument>(
                Builders<DefinitionDocument>.IndexKeys
                    .Ascending(d => d.DefinitionId)
                    .Ascending(d => d.Version),
                new CreateIndexOptions { Name = "ux_definitions_id_version", Unique = true }),
            cancellationToken: ct);
}
```

- [ ] **Step 5: Write the store**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/MongoDefinitionStore.cs`:

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo half of the catalog, behaviorally identical to PgDefinitionStore and proven so by the
/// shared DefinitionStoreContractTests suite. Version assignment is arbitrated by the unique
/// (definitionId, version) index, never by a pre-check.
/// </summary>
/// <remarks>Public rather than internal: the contract-test subclass constructs this type directly from
/// a separate test assembly, without going through DI.</remarks>
public sealed class MongoDefinitionStore : IDefinitionStore
{
    private const int PublishAttempts = 3;

    private readonly IMongoCollection<DefinitionDocument> _collection;

    public MongoDefinitionStore(IMongoDatabase database)
    {
        _collection = database.GetCollection<DefinitionDocument>("definitions");
    }

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var hash = DefinitionContentHash.Of(draft.Text);
        var kind = draft.Kind.ToString();

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            var latest = await LatestDocument(draft.Id, activeOnly: false, ct);

            if (latest is not null && latest.Kind == kind && latest.ContentHash == hash)
            {
                return new PublishOutcome(ToRecord(latest), Created: false);
            }

            var version = (latest?.Version ?? 0) + 1;
            var document = new DefinitionDocument
            {
                Id = DefinitionDocument.KeyFor(draft.Id, version),
                DefinitionId = draft.Id,
                Version = version,
                Kind = kind,
                Text = draft.Text,
                ContentHash = hash,
                Status = DefinitionStatus.Active.ToString(),
                CreatedUtc = DateTime.UtcNow,
                CreatedBy = draft.CreatedBy,
            };

            try
            {
                await _collection.InsertOneAsync(document, cancellationToken: ct);
                return new PublishOutcome(ToRecord(document), Created: true);
            }
            catch (Exception ex) when (MongoDuplicateKeyClassifier.IsDuplicateKey(ex))
            {
                // Another publisher took this version. Recompute from a fresh read.
            }
        }

        return Error.Conflict(
            $"definition {draft.Id} could not be versioned after {PublishAttempts} attempts under concurrent publishes");
    }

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

        var cursor = await _collection.FindAsync(filter, cancellationToken: ct);
        var documents = await cursor.ToListAsync(ct);

        // Collapsed to one row per id in memory, matching PgDefinitionStore. An aggregation pipeline
        // would do it server-side and would be the right call once paging exists; today it would be a
        // second idiom for a catalog small enough not to need one.
        return documents
            .GroupBy(d => d.DefinitionId)
            .Select(g => g.OrderByDescending(d => d.Version).First())
            .OrderBy(d => d.DefinitionId, StringComparer.Ordinal)
            .Select(ToSummary)
            .ToList();
    }

    public async Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        var document = await LatestDocument(id, activeOnly: true, ct);
        return document is null ? Error.NotFound($"definition {id} not found") : ToRecord(document);
    }

    public async Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        var cursor = await _collection.FindAsync(
            Builders<DefinitionDocument>.Filter.Eq(d => d.Id, DefinitionDocument.KeyFor(id, version)),
            cancellationToken: ct);
        var document = await cursor.FirstOrDefaultAsync(ct);

        return document is null
            ? Error.NotFound($"definition {id} version {version} not found")
            : ToRecord(document);
    }

    public async Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        var result = await _collection.UpdateOneAsync(
            Builders<DefinitionDocument>.Filter.Eq(d => d.Id, DefinitionDocument.KeyFor(id, version)),
            Builders<DefinitionDocument>.Update.Set(d => d.Status, DefinitionStatus.Deprecated.ToString()),
            cancellationToken: ct);

        // MatchedCount, not ModifiedCount: deprecating an already-deprecated version modifies nothing
        // and must still succeed, because DELETE is idempotent.
        return result.MatchedCount == 0
            ? Error.NotFound($"definition {id} version {version} not found")
            : Unit.Value;
    }

    private async Task<DefinitionDocument?> LatestDocument(string id, bool activeOnly, CancellationToken ct)
    {
        var builder = Builders<DefinitionDocument>.Filter;
        var filter = builder.Eq(d => d.DefinitionId, id);
        if (activeOnly)
        {
            filter &= builder.Eq(d => d.Status, DefinitionStatus.Active.ToString());
        }

        var cursor = await _collection.FindAsync(
            filter,
            new FindOptions<DefinitionDocument>
            {
                Sort = Builders<DefinitionDocument>.Sort.Descending(d => d.Version),
                Limit = 1,
            },
            ct);

        return await cursor.FirstOrDefaultAsync(ct);
    }

    private static DefinitionRecord ToRecord(DefinitionDocument d) => new(
        d.DefinitionId,
        d.Version,
        Enum.Parse<DefinitionKind>(d.Kind),
        d.Text,
        d.ContentHash,
        Enum.Parse<DefinitionStatus>(d.Status),
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.CreatedBy);

    private static DefinitionSummary ToSummary(DefinitionDocument d) => new(
        d.DefinitionId,
        d.Version,
        Enum.Parse<DefinitionKind>(d.Kind),
        d.ContentHash,
        Enum.Parse<DefinitionStatus>(d.Status),
        DateTime.SpecifyKind(d.CreatedUtc, DateTimeKind.Utc),
        d.CreatedBy);
}
```

- [ ] **Step 6: Write the registration**

Create `service/src/Shokunin.Modules.Definitions.Persistence.Mongo/DefinitionsMongoRegistration.cs`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo half of the catalog's module-store split (ADR-0021): registers the store against the
/// shared IMongoDatabase the Mongo adapter already registered — this method registers only the store
/// and its schema initializer, never the shared resource itself.
/// </summary>
public static class DefinitionsMongoRegistration
{
    public static IServiceCollection AddDefinitionsMongoPersistence(this IServiceCollection services)
    {
        services.AddSingleton<IDefinitionStore, MongoDefinitionStore>();

        services.AddScoped<ISchemaInitializer>(sp =>
            new MongoDefinitionsSchemaInitializer(sp.GetRequiredService<IMongoDatabase>()));

        return services;
    }
}
```

- [ ] **Step 7: Run the Mongo contract suite to verify it passes**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~MongoDefinitionStoreTests -maxcpucount:1`
- Expected: PASS — the same thirteen facts the Postgres subclass runs.

- [ ] **Step 8: Run both subclasses together**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~DefinitionStore -maxcpucount:1`
- Expected: PASS, twenty-six facts.

- [ ] **Step 9: Commit**

```bash
git add service/src/Shokunin.Modules.Definitions.Persistence.Mongo service/tests/Shokunin.IntegrationTests Shokunin.sln
git commit -m "feat(definitions): mongo catalog store behind the same contract suite"
```

---

## Task 6: The five endpoints

The HTTP surface. Publish needs `201` with a `Location` on a new version and `200` on a content-hash match, which `ResultEndpoint` cannot express today — it only sends `200`. That gets fixed once, in `ResultEndpoint`, rather than by one endpoint inventing its own status handling, which is the entire reason the base class exists.

`Text` travels the wire as a `string`, not a `JsonElement?`. That is deliberate and it sidesteps the roadmap's known codegen trap: a schema for `JsonElement?` carries no `type` keyword, so the generated TypeScript types it `void | null`. A definition is stored as raw text verbatim — these are the bytes Slice 2 replays for a pinned entity — so a string is the honest wire shape here, and the trap does not bite. Note the divergence from the spec's codegen section in Task 9's report.

**Files:**
- Modify: `service/src/Shokunin.Web/ResultEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Transport/DefinitionContracts.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Transport/PublishDefinitionEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Transport/ListDefinitionsEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Transport/GetLatestDefinitionEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Transport/GetDefinitionVersionEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Definitions/Transport/DeprecateDefinitionEndpoint.cs`
- Create: `service/src/Shokunin.Modules.Definitions/DefinitionsModule.cs`
- Modify: `service/src/Shokunin.Host/Program.cs`
- Modify: `service/src/Shokunin.Host/Shokunin.Host.csproj`
- Create: `service/tests/Shokunin.IntegrationTests/DefinitionEndpointTests.cs`

**Interfaces:**
- Consumes: `DefinitionPublisher` returning `Result<PublishOutcome>` (Task 3), `IDefinitionStore` and the domain records including `PublishOutcome` (Task 2), `DefinitionsPostgresRegistration.AddDefinitionsPostgresPersistence` (Task 4), `ICurrentUser`, `ResultEndpoint`.
- Produces: `DefinitionsModule : IModule`; the five endpoints; the wire DTOs `PublishDefinitionRequest`, `DefinitionResponse`, `DefinitionSummaryResponse`, `ListDefinitionsRequest`, `ListDefinitionsResponse`, `GetDefinitionRequest`, `GetDefinitionVersionRequest`, `DeprecateDefinitionRequest`, `DeprecateDefinitionResponse`; and `ResultEndpoint.SendResultAsync` with a `createdLocation` selector. Task 7 consumes `DefinitionsModule`.

- [ ] **Step 1: Confirm the FastEndpoints 8.2.0 send API for a 201**

`Send.OkAsync` is the only sender used in this repo so far. Confirm the name and signature of the arbitrary-status sender before writing Step 3 against a guess. Expected: `Send.ResponseAsync(TResponse response, int statusCode, CancellationToken ct)`.

- Run: `dotnet build service/src/Shokunin.Web -maxcpucount:1` after writing Step 3
- Expected: build succeeded. If `Send.ResponseAsync` does not resolve, list the members of `Send` from the IDE or from `FastEndpoints.dll` and use the arbitrary-status overload that exists; do not fall back to writing `HttpContext.Response.StatusCode` and calling `Send.OkAsync`, which sets the status twice.

- [ ] **Step 2: Write the failing endpoint tests**

Create `service/tests/Shokunin.IntegrationTests/DefinitionEndpointTests.cs`:

```csharp
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The catalog's HTTP surface end to end through the real host: real Postgres, real schema
/// initializers, real module discovery. No polling and no background work, so nothing here needs
/// TestTimeouts treatment — every assertion is on a completed response.</summary>
public class DefinitionEndpointTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    private const string Statechart = """
        {"entityType":"ticket","initial":"open","states":{"open":{"on":{}}}}
        """;

    private static object PublishBody(string id, string text, string kind = "Statechart") =>
        new { id, kind, text };

    [Fact]
    public async Task Publishing_a_new_definition_returns_201_with_a_location()
    {
        var response = await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-new", Statechart));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Be("/v1/definitions/ep-new/versions/1");

        var body = await response.Content.ReadFromJsonAsync<DefinitionPayload>();
        body!.Version.Should().Be(1);
        body.Status.Should().Be("Active");
        body.Text.Should().Be(Statechart);
    }

    [Fact]
    public async Task Republishing_identical_content_returns_200_with_the_existing_version()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-idempotent", Statechart));
        var second = await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-idempotent", Statechart));

        second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await second.Content.ReadFromJsonAsync<DefinitionPayload>())!.Version.Should().Be(1);
    }

    [Fact]
    public async Task An_unloadable_definition_is_rejected_with_400()
    {
        var response = await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-broken", "{ not json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_unknown_kind_is_rejected_with_400()
    {
        var response = await _client.PostAsJsonAsync(
            "/v1/definitions", PublishBody("ep-kind", Statechart, "Interpretive Dance"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Listing_returns_the_latest_version_of_each_id()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-list", Statechart));
        await _client.PostAsJsonAsync(
            "/v1/definitions",
            PublishBody("ep-list", """{"entityType":"ticket","initial":"open","states":{"open":{"on":{}},"shut":{"on":{}}}}"""));

        var listed = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions");

        listed!.Definitions.Should().Contain(d => d.Id == "ep-list" && d.Version == 2);
        listed.Definitions.Should().NotContain(d => d.Id == "ep-list" && d.Version == 1);
    }

    [Fact]
    public async Task Reading_the_latest_version_returns_its_full_text()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-latest", Statechart));

        var body = await _client.GetFromJsonAsync<DefinitionPayload>("/v1/definitions/ep-latest");

        body!.Version.Should().Be(1);
        body.Text.Should().Be(Statechart);
    }

    [Fact]
    public async Task Reading_an_unknown_definition_returns_404()
    {
        var response = await _client.GetAsync("/v1/definitions/no-such-definition");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_deprecated_version_disappears_from_the_listing_but_stays_readable()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-deprecate", Statechart));

        var deleted = await _client.DeleteAsync("/v1/definitions/ep-deprecate/versions/1");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);

        var listed = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions");
        listed!.Definitions.Should().NotContain(d => d.Id == "ep-deprecate");

        var pinned = await _client.GetFromJsonAsync<DefinitionPayload>("/v1/definitions/ep-deprecate/versions/1");
        pinned!.Text.Should().Be(Statechart, "an entity pinned to a deprecated version must keep resolving");
        pinned.Status.Should().Be("Deprecated");
    }

    [Fact]
    public async Task Deprecating_an_unknown_version_returns_404()
    {
        var response = await _client.DeleteAsync("/v1/definitions/ep-absent/versions/9");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Deprecating_twice_is_idempotent()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-twice", Statechart));

        await _client.DeleteAsync("/v1/definitions/ep-twice/versions/1");
        var again = await _client.DeleteAsync("/v1/definitions/ep-twice/versions/1");

        again.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Listing_can_include_deprecated_versions_and_filter_by_kind()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-filter", Statechart));
        await _client.DeleteAsync("/v1/definitions/ep-filter/versions/1");

        var included = await _client.GetFromJsonAsync<ListPayload>(
            "/v1/definitions?includeDeprecated=true&type=Statechart");

        included!.Definitions.Should().Contain(d => d.Id == "ep-filter" && d.Status == "Deprecated");
    }

    private sealed class DefinitionPayload
    {
        public string Id { get; set; } = "";
        public int Version { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public string ContentHash { get; set; } = "";
        public string Status { get; set; } = "";
        public string? CreatedBy { get; set; }
    }

    private sealed class ListPayload
    {
        public DefinitionPayload[] Definitions { get; set; } = [];
    }
}
```

- [ ] **Step 3: Teach `ResultEndpoint` about 201**

Replace the body of `service/src/Shokunin.Web/ResultEndpoint.cs` with:

```csharp
using FastEndpoints;
using Shokunin.SharedKernel;

namespace Shokunin.Web;

/// <summary>Base endpoint that turns a Result envelope into a transport response: success sends the
/// mapped body, failure maps the error kind to an HTTP status. One place, so no endpoint invents its
/// own status handling.</summary>
public abstract class ResultEndpoint<TRequest, TResponse> : Endpoint<TRequest, TResponse>
    where TRequest : notnull
{
    protected Task SendResultAsync<T>(Result<T> result, Func<T, TResponse> map, CancellationToken ct) =>
        SendResultAsync(result, map, _ => null, ct);

    /// <summary>The creating overload: <paramref name="createdLocation"/> returns the Location value
    /// for a success that created something, or null for one that did not. It is a function of the
    /// VALUE rather than a flag on the call, because the only endpoint that needs it — publish — is
    /// also content-hash idempotent, so whether a given success created anything is knowable only from
    /// what came back. Kept here rather than in that endpoint so status handling stays in one
    /// place.</summary>
    protected async Task SendResultAsync<T>(
        Result<T> result, Func<T, TResponse> map, Func<T, string?> createdLocation, CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            var location = createdLocation(result.Value!);
            if (location is null)
            {
                await Send.OkAsync(map(result.Value!), ct);
                return;
            }

            HttpContext.Response.Headers.Location = location;
            await Send.ResponseAsync(map(result.Value!), 201, ct);
            return;
        }

        var status = result.Error!.Kind switch
        {
            ErrorKind.NotFound => 404,
            ErrorKind.Validation => 400,
            ErrorKind.Conflict => 409,
            _ => 500,
        };
        AddError(result.Error.Message);
        await Send.ErrorsAsync(status, ct);
    }
}
```

- [ ] **Step 4: Write the wire DTOs**

Create `service/src/Shokunin.Modules.Definitions/Transport/DefinitionContracts.cs`:

```csharp
using System;
using Shokunin.Modules.Definitions.Domain;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>
/// The catalog's wire shapes.
/// </summary>
/// <remarks>
/// Text is a string, not a JsonElement. A schema for JsonElement? carries no "type" keyword, so the
/// generated TypeScript client types such a field as "void | null" — a known, tracked defect on
/// GetInstanceStatusEndpoint. It does not apply here, and not by luck: the catalog stores raw text
/// verbatim, because those are the bytes an entity pinned to this version replays for its whole life.
/// Parsing and re-serializing it on the way out would change the bytes.
/// </remarks>
public sealed class PublishDefinitionRequest
{
    public string Id { get; set; } = "";

    /// <summary>"Workflow" or "Statechart", parsed case-insensitively. A string rather than the enum so
    /// an unknown value is a 400 the endpoint words itself, not a model-binding failure.</summary>
    public string Kind { get; set; } = "";

    public string Text { get; set; } = "";
}

public sealed class DefinitionResponse
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }

    public static DefinitionResponse From(DefinitionRecord r) => new()
    {
        Id = r.Id,
        Version = r.Version,
        Kind = r.Kind.ToString(),
        Text = r.Text,
        ContentHash = r.ContentHash,
        Status = r.Status.ToString(),
        CreatedUtc = r.CreatedUtc,
        CreatedBy = r.CreatedBy,
    };
}

public sealed class DefinitionSummaryResponse
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Kind { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string? CreatedBy { get; set; }

    public static DefinitionSummaryResponse From(DefinitionSummary s) => new()
    {
        Id = s.Id,
        Version = s.Version,
        Kind = s.Kind.ToString(),
        ContentHash = s.ContentHash,
        Status = s.Status.ToString(),
        CreatedUtc = s.CreatedUtc,
        CreatedBy = s.CreatedBy,
    };
}

/// <summary>Two public properties, so FastEndpoints.Swagger builds a schema for it. Issue #24's
/// NotSupportedException needs a request DTO with ZERO public properties; the roadmap predicted this
/// endpoint would be the first to hit that trap and it is wrong. Do not add ExcludeFromDescription()
/// here — see Task 9.</summary>
public sealed class ListDefinitionsRequest
{
    /// <summary>Bound from the "type" query parameter for the caller, named Kind internally so it never
    /// reads as System.Type. Null means every kind.</summary>
    [FastEndpoints.BindFrom("type")]
    public string? Kind { get; set; }

    public bool IncludeDeprecated { get; set; }
}

/// <summary>Wrapped in an object rather than returned as a bare array: a top-level array has nowhere to
/// grow a paging cursor when Slice 4 arrives, and changing the envelope later is a breaking change
/// where adding a field to one is not.</summary>
public sealed class ListDefinitionsResponse
{
    public DefinitionSummaryResponse[] Definitions { get; set; } = [];
}

public sealed class GetDefinitionRequest
{
    public string Id { get; set; } = "";
}

public sealed class GetDefinitionVersionRequest
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
}

public sealed class DeprecateDefinitionRequest
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
}

public sealed class DeprecateDefinitionResponse
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
    public string Status { get; set; } = "";
}
```

- [ ] **Step 5: Write the five endpoints**

Create `service/src/Shokunin.Modules.Definitions/Transport/PublishDefinitionEndpoint.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>Publishes a definition. 201 with a Location on a new version, 200 on a content-hash match
/// against the current latest, 400 carrying the loader's own message when it does not load.</summary>
/// <remarks>Created versus existing is not inferred here — PublishOutcome.Created carries it out of the
/// store, which is the only place that knows. Inferring it would mean an extra read on the publish path
/// to reconstruct a fact that was already established one call earlier, and a content-hash match
/// returns a perfectly ordinary record with nothing to distinguish it.</remarks>
internal sealed class PublishDefinitionEndpoint(DefinitionPublisher publisher, ICurrentUser currentUser)
    : ResultEndpoint<PublishDefinitionRequest, DefinitionResponse>
{
    public override void Configure()
    {
        Post("/v1/definitions");
        AllowAnonymous();
    }

    public override async Task HandleAsync(PublishDefinitionRequest req, CancellationToken ct)
    {
        if (!Enum.TryParse<DefinitionKind>(req.Kind, ignoreCase: true, out var kind))
        {
            await SendResultAsync(
                Result<PublishOutcome>.Failure(
                    Error.Validation($"unknown definition kind '{req.Kind}'; expected 'Workflow' or 'Statechart'")),
                outcome => DefinitionResponse.From(outcome.Record),
                ct);
            return;
        }

        // CreatedBy comes from the ambient caller, never from the body: an unattributed publish is
        // better than one attributed to whatever the request claimed.
        var result = await publisher.Publish(
            new DefinitionDraft(req.Id, kind, req.Text, currentUser.Actor), ct);

        await SendResultAsync(
            result,
            outcome => DefinitionResponse.From(outcome.Record),
            outcome => outcome.Created
                ? $"/v1/definitions/{outcome.Record.Id}/versions/{outcome.Record.Version}"
                : null,
            ct);
    }
}
```

Create `service/src/Shokunin.Modules.Definitions/Transport/ListDefinitionsEndpoint.cs`:

```csharp
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>The latest version of every definition, so a caller can discover what is deployable before
/// asking to run it. Deprecated versions are hidden unless asked for.</summary>
internal sealed class ListDefinitionsEndpoint(IDefinitionStore store)
    : ResultEndpoint<ListDefinitionsRequest, ListDefinitionsResponse>
{
    public override void Configure()
    {
        Get("/v1/definitions");
        AllowAnonymous();
    }

    public override async Task HandleAsync(ListDefinitionsRequest req, CancellationToken ct)
    {
        DefinitionKind? kind = null;
        if (!string.IsNullOrWhiteSpace(req.Kind))
        {
            if (!Enum.TryParse<DefinitionKind>(req.Kind, ignoreCase: true, out var parsed))
            {
                await SendResultAsync(
                    Result<ListDefinitionsResponse>.Failure(
                        Error.Validation($"unknown definition kind '{req.Kind}'; expected 'Workflow' or 'Statechart'")),
                    r => r,
                    ct);
                return;
            }

            kind = parsed;
        }

        var summaries = await store.List(new DefinitionQuery(kind, req.IncludeDeprecated), ct);

        Result<ListDefinitionsResponse> result = new ListDefinitionsResponse
        {
            Definitions = summaries.Select(DefinitionSummaryResponse.From).ToArray(),
        };

        await SendResultAsync(result, r => r, ct);
    }
}
```

Create `service/src/Shokunin.Modules.Definitions/Transport/GetLatestDefinitionEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>The latest ACTIVE version of one definition, full text included.</summary>
internal sealed class GetLatestDefinitionEndpoint(IDefinitionStore store)
    : ResultEndpoint<GetDefinitionRequest, DefinitionResponse>
{
    public override void Configure()
    {
        Get("/v1/definitions/{id}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetDefinitionRequest req, CancellationToken ct) =>
        await SendResultAsync(await store.Latest(req.Id, ct), DefinitionResponse.From, ct);
}
```

Create `service/src/Shokunin.Modules.Definitions/Transport/GetDefinitionVersionEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>One exact version, readable even when deprecated — an entity pinned to a deprecated
/// version must keep resolving for its whole life, which is the contract Slice 2 builds on.</summary>
internal sealed class GetDefinitionVersionEndpoint(IDefinitionStore store)
    : ResultEndpoint<GetDefinitionVersionRequest, DefinitionResponse>
{
    public override void Configure()
    {
        Get("/v1/definitions/{id}/versions/{version}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(GetDefinitionVersionRequest req, CancellationToken ct) =>
        await SendResultAsync(await store.Get(req.Id, req.Version, ct), DefinitionResponse.From, ct);
}
```

Create `service/src/Shokunin.Modules.Definitions/Transport/DeprecateDefinitionEndpoint.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Web;

namespace Shokunin.Modules.Definitions.Transport;

/// <summary>Soft deprecation. A hard delete would strand every entity pinned to this version and fail
/// at dispatch time, far from the delete that caused it — so this hides the version from the default
/// listing and stops new entities pinning it, and never removes anything.</summary>
/// <remarks>200 with a body rather than 204: the response says which version is now deprecated, which
/// makes an idempotent repeat self-describing instead of silent.</remarks>
internal sealed class DeprecateDefinitionEndpoint(IDefinitionStore store)
    : ResultEndpoint<DeprecateDefinitionRequest, DeprecateDefinitionResponse>
{
    public override void Configure()
    {
        Delete("/v1/definitions/{id}/versions/{version}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(DeprecateDefinitionRequest req, CancellationToken ct)
    {
        var deprecated = await store.Deprecate(req.Id, req.Version, ct);

        Result<DeprecateDefinitionResponse> result = deprecated.IsSuccess
            ? new DeprecateDefinitionResponse
            {
                Id = req.Id,
                Version = req.Version,
                Status = DefinitionStatus.Deprecated.ToString(),
            }
            : deprecated.Error!;

        await SendResultAsync(result, r => r, ct);
    }
}
```

- [ ] **Step 6: Write the module and wire the host**

Create `service/src/Shokunin.Modules.Definitions/DefinitionsModule.cs`:

```csharp
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Definition;

namespace Shokunin.Modules.Definitions;

/// <summary>
/// This module's OWN registrations only. Provider persistence — the IDefinitionStore implementation
/// and its ISchemaInitializer — is wired EXPLICITLY at the composition root (ADR-0021), never here and
/// never via an auto-discovered IModule: a process referencing more than one provider's persistence
/// assembly (as the integration test project does) would otherwise wire two backends into one host.
/// </summary>
/// <remarks>ShokuninDefinitionLoader is deliberately NOT registered here. The Workflows module already
/// registers it as a singleton along with the binder registry, schema provider, and error-policy store
/// it depends on, and registering a second one would give this module a loader whose stores are not the
/// ones the workflow host reads from. StatechartLoader is stateless and has no such registration
/// anywhere yet, so this module owns it.</remarks>
internal sealed class DefinitionsModule : IModule
{
    public void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<StatechartLoader>();
        services.AddScoped<DefinitionPublisher>();
    }
}
```

If `dotnet build` reports that `ShokuninDefinitionLoader` cannot be resolved when `DefinitionPublisher` is constructed, that is the registration-order fact above surfacing: the Workflows module registers it, and both modules are registered before anything resolves, so the fix is never to add a second registration here. Confirm `WorkflowsModule.Register` still contains `services.AddSingleton<ShokuninDefinitionLoader>()`.

Add to `service/src/Shokunin.Host/Shokunin.Host.csproj`, in the same `ItemGroup` as the other module references:

```xml
    <ProjectReference Include="..\Shokunin.Modules.Definitions\Shokunin.Modules.Definitions.csproj" />
    <ProjectReference Include="..\Shokunin.Modules.Definitions.Persistence.Postgres\Shokunin.Modules.Definitions.Persistence.Postgres.csproj" />
```

In `service/src/Shokunin.Host/Program.cs`, add the using directive alongside the existing persistence ones:

```csharp
using Shokunin.Modules.Definitions.Persistence.Postgres;
```

and add this line immediately after the existing `builder.Services.AddTriagePostgresPersistence(connectionString);`:

```csharp
builder.Services.AddDefinitionsPostgresPersistence(connectionString);
```

- [ ] **Step 7: Run the endpoint tests**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~DefinitionEndpointTests -maxcpucount:1`
- Expected: PASS, eleven facts. Requires Docker running.

If `SK0001` or `SK0003` fires, an endpoint is not deriving from `ResultEndpoint` or its route is not a versioned string literal. Both are build errors by design; fix the endpoint, never the analyzer.

- [ ] **Step 8: Confirm the OpenAPI document still builds**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~OpenApiDocumentTests -maxcpucount:1`
- Expected: PASS. A `NotSupportedException` here would be issue #24, and it must not fire: `ListDefinitionsRequest` has two public properties.

- [ ] **Step 9: Commit**

```bash
git add service/src/Shokunin.Web/ResultEndpoint.cs service/src/Shokunin.Modules.Definitions service/src/Shokunin.Host service/tests/Shokunin.IntegrationTests/DefinitionEndpointTests.cs
git commit -m "feat(definitions): list, read, publish, and deprecate over HTTP"
```

---

## Task 7: The Contracts assembly and the Workflows seeder

Without this task the catalog is decorative until Slice 2 and nothing proves the versioning works against a real definition. `WorkflowsInitializer` currently reads its embedded `triage-workflow.json` and registers it straight into `IWorkflowRegistry`. It now publishes through the catalog and registers from what it reads back — which also makes it the first cross-module call in this repo, and therefore the thing `SK0008` (Task 8) exists to police.

**Files:**
- Create: `service/src/Shokunin.Modules.Definitions.Contracts/Shokunin.Modules.Definitions.Contracts.csproj`
- Create: `service/src/Shokunin.Modules.Definitions.Contracts/IDefinitionCatalog.cs`
- Create: `service/src/Shokunin.Modules.Definitions/DefinitionCatalogAdapter.cs`
- Modify: `service/src/Shokunin.Modules.Definitions/DefinitionsModule.cs`
- Modify: `service/src/Shokunin.Modules.Workflows/WorkflowsInitializer.cs`
- Modify: `service/src/Shokunin.Modules.Workflows/Shokunin.Modules.Workflows.csproj`
- Create: `service/tests/Shokunin.IntegrationTests/SeededDefinitionTests.cs`
- Modify: `Shokunin.sln`

**Interfaces:**
- Consumes: `DefinitionPublisher`, `IDefinitionStore`, the domain records (Tasks 2-3).
- Produces: `Shokunin.Modules.Definitions.Contracts.IDefinitionCatalog` with `Task<CatalogEntry> PublishAndRead(string id, string kind, string text, CancellationToken ct)` and `Task<CatalogEntry?> Read(string id, int version, CancellationToken ct)`, plus `public sealed record CatalogEntry(string Id, int Version, string Kind, string Text)`.

- [ ] **Step 1: Create the Contracts assembly**

Create `service/src/Shokunin.Modules.Definitions.Contracts/Shokunin.Modules.Definitions.Contracts.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <!-- Deliberately references nothing. A Contracts assembly that reaches into the shared kernel, the
       web layer, or an engine library stops being a narrow surface and starts being a second front
       door. ModuleDiscovery excludes "*.Contracts" from module registration by name, so nothing here
       is ever scanned for an IModule. -->
</Project>
```

```bash
dotnet sln Shokunin.sln add service/src/Shokunin.Modules.Definitions.Contracts/Shokunin.Modules.Definitions.Contracts.csproj
```

Create `service/src/Shokunin.Modules.Definitions.Contracts/IDefinitionCatalog.cs`:

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Modules.Definitions.Contracts;

/// <summary>One version of one definition, as another module sees it. Deliberately narrower than
/// DefinitionRecord: deprecation status, content hash, publishing actor, and created timestamp are
/// catalog concerns and do not leak across the module boundary.</summary>
public sealed record CatalogEntry(string Id, int Version, string Kind, string Text);

/// <summary>
/// The catalog's entire cross-module surface: publish, and read back one pinned version. Listing,
/// deprecation, and actors are not here, because no other module has any business doing them.
/// </summary>
/// <remarks>
/// Kind travels as a string rather than as DefinitionKind, so the enum stays an internal detail of the
/// Definitions module and a caller does not take a type dependency on it to make one call. An unknown
/// kind fails the publish the same way an unknown kind on the HTTP surface does.
/// </remarks>
public interface IDefinitionCatalog
{
    /// <summary>Publishes the text and returns the version now current for that id — a new one if the
    /// content changed, the existing one if it did not. Throws when the definition does not load or the
    /// publish conflicts, because a module seeding at startup has no Result envelope to inspect and a
    /// silent failure here would leave the host running with no registered definition.</summary>
    Task<CatalogEntry> PublishAndRead(string id, string kind, string text, CancellationToken ct);

    /// <summary>Reads one exact version, deprecated or not. Null when it does not exist.</summary>
    Task<CatalogEntry?> Read(string id, int version, CancellationToken ct);
}
```

- [ ] **Step 2: Write the failing seeder test**

Create `service/tests/Shokunin.IntegrationTests/SeededDefinitionTests.cs`:

```csharp
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The catalog is not decorative: the Workflows module seeds its embedded triage definition
/// through it at boot and registers from what it reads back. Without this the versioning semantics
/// would be unexercised by anything but tests until Slice 2.</summary>
public class SeededDefinitionTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task The_triage_workflow_is_in_the_catalog_after_boot()
    {
        var listed = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions?type=Workflow");

        listed!.Definitions.Should().Contain(d => d.Id == "triage-workflow" && d.Version == 1);
    }

    [Fact]
    public async Task The_seeded_text_is_readable_and_non_empty()
    {
        var body = await _client.GetFromJsonAsync<DefinitionPayload>("/v1/definitions/triage-workflow");

        body!.Kind.Should().Be("Workflow");
        body.Text.Should().NotBeNullOrWhiteSpace();
    }

    private sealed class DefinitionPayload
    {
        public string Id { get; set; } = "";
        public int Version { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
    }

    private sealed class ListPayload
    {
        public DefinitionPayload[] Definitions { get; set; } = [];
    }
}
```

The "a second boot does not mint a second version" fact cannot be written here: `SkeletonAppFactory` builds a fresh Postgres container per factory, and this repo's `xunit.runner.json` forbids two live factories at once. It is covered instead by the idempotence facts in Tasks 3, 4, and 5, which test the same code path the seeder uses. Record that in the task report rather than writing a fact that proves nothing.

- [ ] **Step 3: Run to verify it fails**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter FullyQualifiedName~SeededDefinitionTests -maxcpucount:1`
- Expected: FAIL — the listing is empty and the read returns 404, because nothing seeds yet.

- [ ] **Step 4: Write the adapter and register it**

Create `service/src/Shokunin.Modules.Definitions/DefinitionCatalogAdapter.cs`:

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Definitions.Contracts;
using Shokunin.Modules.Definitions.Domain;

namespace Shokunin.Modules.Definitions;

/// <summary>Implements the cross-module surface over the module's own domain service and port. The
/// translation is deliberate rather than incidental: it is what keeps DefinitionKind, DefinitionStatus,
/// Result, and Error out of every other module's compile-time graph.</summary>
internal sealed class DefinitionCatalogAdapter(DefinitionPublisher publisher, IDefinitionStore store)
    : IDefinitionCatalog
{
    public async Task<CatalogEntry> PublishAndRead(string id, string kind, string text, CancellationToken ct)
    {
        if (!Enum.TryParse<DefinitionKind>(kind, ignoreCase: true, out var parsed))
        {
            throw new InvalidOperationException(
                $"Unknown definition kind '{kind}'; expected 'Workflow' or 'Statechart'.");
        }

        var result = await publisher.Publish(new DefinitionDraft(id, parsed, text, "svc:seeder"), ct);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(
                $"Publishing definition '{id}' failed: {result.Error!.Message}");
        }

        // Created is deliberately ignored here: a seeder wants the current version, and whether this
        // boot minted it or an earlier one did is exactly the difference it must not care about.
        var record = result.Value!.Record;
        return new CatalogEntry(record.Id, record.Version, record.Kind.ToString(), record.Text);
    }

    public async Task<CatalogEntry?> Read(string id, int version, CancellationToken ct)
    {
        var result = await store.Get(id, version, ct);
        return result.IsSuccess
            ? new CatalogEntry(result.Value!.Id, result.Value.Version, result.Value.Kind.ToString(), result.Value.Text)
            : null;
    }
}
```

In `service/src/Shokunin.Modules.Definitions/DefinitionsModule.cs`, add to `Register`:

```csharp
        services.AddScoped<Contracts.IDefinitionCatalog, DefinitionCatalogAdapter>();
```

Add the Contracts project reference to `service/src/Shokunin.Modules.Definitions/Shokunin.Modules.Definitions.csproj`:

```xml
    <ProjectReference Include="..\Shokunin.Modules.Definitions.Contracts\Shokunin.Modules.Definitions.Contracts.csproj" />
```

- [ ] **Step 5: Rewire the Workflows seeder**

Add to `service/src/Shokunin.Modules.Workflows/Shokunin.Modules.Workflows.csproj`, in the existing `ItemGroup`:

```xml
    <!-- The ONLY legal way to reach another module (SK0008): its Contracts assembly, never its
         internals. -->
    <ProjectReference Include="..\Shokunin.Modules.Definitions.Contracts\Shokunin.Modules.Definitions.Contracts.csproj" />
```

In `service/src/Shokunin.Modules.Workflows/WorkflowsInitializer.cs`, add these using directives:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Definitions.Contracts;
```

Change the constructor parameter list to take `IServiceScopeFactory scopeFactory` in place of nothing else — the catalog is scoped and this is a singleton hosted service, so it must open its own scope — and replace `StartAsync` with:

```csharp
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Seeded THROUGH the catalog rather than registered straight from the embedded resource, so the
        // catalog is exercised by a real definition at every boot instead of being decorative until
        // Slice 2. Publishing is content-hash idempotent, so a restart re-reads version 1 rather than
        // minting version 2 on every process start.
        //
        // A scope, because IDefinitionCatalog is scoped (it sits over a scoped EF context) and this is
        // a singleton IHostedService. Resolving a scoped service from the root provider throws under
        // ValidateScopes, which Program.cs turns on deliberately.
        using (var scope = scopeFactory.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<IDefinitionCatalog>();
            var entry = await catalog.PublishAndRead(
                "triage-workflow",
                "Workflow",
                ReadEmbeddedDefinition("triage-workflow.json"),
                cancellationToken);

            logger.LogInformation(
                "Registered workflow definition {DefinitionId} version {Version} from the catalog.",
                entry.Id, entry.Version);

            registry.RegisterWorkflow(loader.Load(entry.Text));
        }

        host.OnStepError += enforcer.Handle;
        host.Start();
        _started = true;
    }
```

The schema-initializer loop in `Program.cs` runs after `builder.Build()` and before any `IHostedService`, so the `definitions` table already exists by the time this runs. Do not add an initializer call here.

- [ ] **Step 6: Run the seeder test and the untouched spine**

- Run: `dotnet test service/tests/Shokunin.IntegrationTests --filter "FullyQualifiedName~SeededDefinitionTests|FullyQualifiedName~TriageWorkflowTests" -maxcpucount:1`
- Expected: PASS. `TriageWorkflowTests` must pass unchanged — it is what proves the seeder rewiring did not disturb the workflow spine.

- [ ] **Step 7: Commit**

```bash
git add service/src/Shokunin.Modules.Definitions.Contracts service/src/Shokunin.Modules.Definitions service/src/Shokunin.Modules.Workflows service/tests/Shokunin.IntegrationTests/SeededDefinitionTests.cs Shokunin.sln
git commit -m "feat(definitions): seed the triage workflow through the catalog"
```

---

## Task 8: SK0008, the cross-module rule

ADR-0028 named the trigger: "the day a second `Shokunin.Modules.*` assembly is added to the solution, this ADR's gap becomes real and the rule should land alongside it, not after." That day is this slice. A module may reference another module only through its `.Contracts` assembly.

The trap that sinks a naive implementation: a prefix rule of the form "assembly A references assembly B" red-lights every provider adapter on its first build. `Shokunin.Modules.Definitions.Persistence.Postgres` references `Shokunin.Modules.Definitions` to see the port, and that is a sub-assembly of the *same* module, not a cross-module reach. Module identity is therefore the first segment after `Shokunin.Modules.`, and everything beneath it is internal.

**Files:**
- Create: `tools/analyzers/Shokunin.Analyzers/ModuleIdentity.cs`
- Create: `tools/analyzers/Shokunin.Analyzers/CrossModuleReferenceAnalyzer.cs`
- Create: `tools/analyzers/Shokunin.Analyzers.Tests/ModuleIdentityTests.cs`
- Create: `tools/analyzers/Shokunin.Analyzers.Tests/Sk0008Tests.cs`
- Modify: `tools/analyzers/Shokunin.Analyzers/ArchLayers.txt` (comment only, no rule line)
- Modify: `tools/analyzers/Shokunin.Analyzers.Tests/AnalyzerTestHarness.cs`

**Interfaces:**
- Consumes: nothing from earlier tasks; validates the assembly graph Tasks 4, 5, and 7 created.
- Produces: `internal static class ModuleIdentity` with `public static string? ModuleOf(string? assemblyName)` and `public static bool IsIllegalReach(string fromAssembly, string toAssembly)`; `CrossModuleReferenceAnalyzer` reporting `SK0008`.

- [ ] **Step 1: Write the failing identity tests**

The decision is pure string logic and deserves facts that need no Roslyn harness at all, because the false-positive case is the one that matters and it must be provable cheaply.

Create `tools/analyzers/Shokunin.Analyzers.Tests/ModuleIdentityTests.cs`:

```csharp
using FluentAssertions;
using Xunit;

namespace Shokunin.Analyzers.Tests;

/// <summary>SK0008's decision, isolated from Roslyn. The false-positive cases below are the reason this
/// rule needs its own identity notion at all: a naive "assembly A references assembly B" prefix rule
/// red-lights four legitimate assemblies on its first build.</summary>
public class ModuleIdentityTests
{
    [Theory]
    [InlineData("Shokunin.Modules.Workflows", "Workflows")]
    [InlineData("Shokunin.Modules.Definitions", "Definitions")]
    [InlineData("Shokunin.Modules.Definitions.Contracts", "Definitions")]
    [InlineData("Shokunin.Modules.Definitions.Persistence.Postgres", "Definitions")]
    [InlineData("Shokunin.Host", null)]
    [InlineData("Shokunin.SharedKernel", null)]
    [InlineData("Shokunin.Persistence.Postgres", null)]
    public void Module_identity_is_the_first_segment_after_the_module_prefix(string assembly, string? expected)
    {
        ModuleIdentity.ModuleOf(assembly).Should().Be(expected);
    }

    [Fact]
    public void A_provider_adapter_reaching_its_own_module_is_legal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Definitions.Persistence.Postgres",
            "Shokunin.Modules.Definitions").Should().BeFalse();
    }

    [Fact]
    public void A_module_reaching_another_modules_contracts_is_legal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions.Contracts").Should().BeFalse();
    }

    [Fact]
    public void A_module_reaching_another_modules_internals_is_illegal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions").Should().BeTrue();
    }

    [Fact]
    public void A_module_reaching_another_modules_provider_adapter_is_illegal()
    {
        ModuleIdentity.IsIllegalReach(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions.Persistence.Postgres").Should().BeTrue();
    }

    [Fact]
    public void A_non_module_assembly_is_out_of_jurisdiction_on_both_sides()
    {
        ModuleIdentity.IsIllegalReach("Shokunin.Host", "Shokunin.Modules.Definitions").Should().BeFalse();
        ModuleIdentity.IsIllegalReach("Shokunin.Modules.Workflows", "Shokunin.SharedKernel").Should().BeFalse();
    }
}
```

The analyzer test project has no `FluentAssertions` reference yet. Add it to `tools/analyzers/Shokunin.Analyzers.Tests/Shokunin.Analyzers.Tests.csproj`:

```xml
    <PackageReference Include="FluentAssertions" />
```

`ModuleIdentity` is `internal`, so the test project needs to see it. Add to `tools/analyzers/Shokunin.Analyzers/Shokunin.Analyzers.csproj`:

```xml
  <ItemGroup>
    <AssemblyAttribute Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute">
      <_Parameter1>Shokunin.Analyzers.Tests</_Parameter1>
    </AssemblyAttribute>
  </ItemGroup>
```

If the existing tests already reach internals (they reference `LayerDependencyAnalyzer.RulesetFileName`, which is `public const` on an `internal static` member set), check whether that attribute is already present before adding a second one.

- [ ] **Step 2: Run to verify they fail**

- Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests --filter FullyQualifiedName~ModuleIdentityTests -maxcpucount:1`
- Expected: FAIL to compile — `ModuleIdentity` does not exist.

- [ ] **Step 3: Write the identity helper**

Create `tools/analyzers/Shokunin.Analyzers/ModuleIdentity.cs`:

```csharp
using System;

namespace Shokunin.Analyzers;

/// <summary>
/// SK0008's notion of "which module does this assembly belong to", and the reach decision built on it.
/// </summary>
/// <remarks>
/// A module's identity is the FIRST segment after "Shokunin.Modules.", and every assembly beneath that
/// segment is internal to the same module: Shokunin.Modules.Definitions.Persistence.Postgres belongs to
/// Definitions, not to some module called "Definitions.Persistence". Without that, the naive rule
/// red-lights four legitimate provider adapters the moment it is switched on, and the natural response
/// to a rule that cries wolf on its first build is to switch it off.
///
/// The .Contracts suffix is the one crossing that is allowed, which is why ModuleDiscovery already
/// excludes "*.Contracts" by name: a Contracts assembly is a public surface, not an internal.
/// </remarks>
internal static class ModuleIdentity
{
    private const string ModulePrefix = "Shokunin.Modules.";
    private const string ContractsSuffix = ".Contracts";

    /// <summary>The module an assembly belongs to, or null when the assembly is not part of any module
    /// (the host, the shared kernel, the web layer, an engine library, a NuGet package).</summary>
    public static string? ModuleOf(string? assemblyName)
    {
        if (assemblyName is null || !assemblyName.StartsWith(ModulePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = assemblyName.Substring(ModulePrefix.Length);
        if (rest.Length == 0)
        {
            return null;
        }

        var dot = rest.IndexOf('.');
        return dot < 0 ? rest : rest.Substring(0, dot);
    }

    /// <summary>True when fromAssembly reaches a DIFFERENT module through anything other than that
    /// module's Contracts assembly.</summary>
    public static bool IsIllegalReach(string fromAssembly, string toAssembly)
    {
        var from = ModuleOf(fromAssembly);
        var to = ModuleOf(toAssembly);

        if (from is null || to is null || string.Equals(from, to, StringComparison.Ordinal))
        {
            return false;
        }

        return !string.Equals(toAssembly, ContractsAssemblyFor(to), StringComparison.Ordinal);
    }

    public static string ContractsAssemblyFor(string module) => ModulePrefix + module + ContractsSuffix;
}
```

- [ ] **Step 4: Run the identity tests**

- Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests --filter FullyQualifiedName~ModuleIdentityTests -maxcpucount:1`
- Expected: PASS, twelve facts.

- [ ] **Step 5: Write the analyzer**

Create `tools/analyzers/Shokunin.Analyzers/CrossModuleReferenceAnalyzer.cs`:

```csharp
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// SK0008: a module may reference another module only through that module's .Contracts assembly.
///
/// Built the same way LayerDependencyAnalyzer is — off the semantic model, per syntax node, using the
/// compilation's assembly name and the resolved type's containing assembly. A cross-module reach is a
/// property of the reference graph, not of a file, so a text search over imports would miss it.
///
/// NotConfigurable, like every other rule in this set: the severity lives in compiled code, so
/// .editorconfig, NoWarn, and #pragma cannot switch it off. ADR-0028 named module number two as the
/// trigger for this rule, and this slice is it.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CrossModuleReferenceAnalyzer : DiagnosticAnalyzer
{
    internal static readonly DiagnosticDescriptor CrossModuleReach = new(
        id: "SK0008",
        title: "Cross-module reference bypasses the Contracts assembly",
        messageFormat: "'{0}' may reach module '{1}' only through '{2}': the type '{3}' lives in '{4}'",
        category: "Architecture",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A module's internals are its own. Move what the caller needs onto that module's .Contracts assembly, or stop reaching across.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(CrossModuleReach);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var assemblyName = context.Compilation.AssemblyName;
        if (ModuleIdentity.ModuleOf(assemblyName) is null)
        {
            // Out of jurisdiction: the host, the shared kernel, the web layer, and every engine library
            // are free to reference whatever they reference.
            return;
        }

        context.RegisterSyntaxNodeAction(
            node => Inspect(node, assemblyName!),
            SyntaxKind.IdentifierName,
            SyntaxKind.GenericName,
            SyntaxKind.QualifiedName);
    }

    private static void Inspect(SyntaxNodeAnalysisContext context, string assemblyName)
    {
        // Same reasoning as LayerDependencyAnalyzer: a QualifiedNameSyntax chain produces one node per
        // segment but every segment resolves within one namespace, so only the outermost is inspected.
        if (context.Node.Parent is QualifiedNameSyntax)
        {
            return;
        }

        var symbol = context.SemanticModel.GetSymbolInfo(context.Node).Symbol;
        var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
        var referenced = type?.ContainingAssembly?.Name;
        if (referenced is null || !ModuleIdentity.IsIllegalReach(assemblyName, referenced))
        {
            return;
        }

        var target = ModuleIdentity.ModuleOf(referenced)!;
        context.ReportDiagnostic(Diagnostic.Create(
            CrossModuleReach,
            context.Node.GetLocation(),
            assemblyName,
            target,
            ModuleIdentity.ContractsAssemblyFor(target),
            type!.Name,
            referenced));
    }
}
```

- [ ] **Step 6: Add the SK0008 harness method and its tests**

`SK0008` is inherently cross-assembly: a single-source compilation puts every declared type in the compilation's own assembly, where the rule correctly stays silent. The harness therefore needs a second project.

Add to `tools/analyzers/Shokunin.Analyzers.Tests/AnalyzerTestHarness.cs`:

```csharp
    /// <summary>Runs CrossModuleReferenceAnalyzer with the test source compiled as
    /// <paramref name="fromAssembly"/> and <paramref name="referencedSource"/> compiled as a SEPARATE
    /// project named <paramref name="referencedAssembly"/>. Two projects, not one file: SK0008 reads
    /// ITypeSymbol.ContainingAssembly, and every type declared in one compilation shares that
    /// compilation's assembly, so a single-source test can only ever prove the silent case.</summary>
    public static async Task VerifyCrossModule(
        string fromAssembly,
        string referencedAssembly,
        string referencedSource,
        string source,
        params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<CrossModuleReferenceAnalyzer, DefaultVerifier>
        {
            TestCode = source,
        };

        test.TestState.AdditionalProjects.Add(referencedAssembly, new ProjectState(
            referencedAssembly, LanguageNames.CSharp, "/Referenced/", "cs"));
        test.TestState.AdditionalProjects[referencedAssembly].Sources.Add(("Referenced.cs", referencedSource));
        test.TestState.AdditionalProjectReferences.Add(referencedAssembly);

        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName(fromAssembly).Solution);
        await test.RunAsync();
    }
```

The `AdditionalProjects` API shape on `Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit 1.1.2` is the one uncertainty in this task. If the two `AdditionalProjects` lines do not compile, the API is a keyed collection with an object-initializer indexer instead; use the shape the compiler accepts and keep the rest identical. If neither shape exists in this version, fall back to adding the second project through `SolutionTransforms` with `solution.AddProject(...)` plus `solution.AddProjectReference(...)`, and record which path was taken in the task report. Do not weaken the tests to fit the harness.

Create `tools/analyzers/Shokunin.Analyzers.Tests/Sk0008Tests.cs`:

```csharp
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0008Tests
{
    private const string DefinitionsInternals = """
        namespace Shokunin.Modules.Definitions.Domain
        {
            public class DefinitionPublisher { }
        }
        """;

    private const string DefinitionsContracts = """
        namespace Shokunin.Modules.Definitions.Contracts
        {
            public interface IDefinitionCatalog { }
        }
        """;

    [Fact]
    public async Task Reaching_another_modules_internals_is_reported()
    {
        const string source = """
            namespace Shokunin.Modules.Workflows
            {
                public class Seeder
                {
                    private readonly {|#0:Shokunin.Modules.Definitions.Domain.DefinitionPublisher|} _publisher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions",
            DefinitionsInternals,
            source,
            new DiagnosticResult("SK0008", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments(
                    "Shokunin.Modules.Workflows",
                    "Definitions",
                    "Shokunin.Modules.Definitions.Contracts",
                    "DefinitionPublisher",
                    "Shokunin.Modules.Definitions"));
    }

    [Fact]
    public async Task Reaching_another_modules_contracts_is_not_reported()
    {
        const string source = """
            namespace Shokunin.Modules.Workflows
            {
                public class Seeder
                {
                    private readonly Shokunin.Modules.Definitions.Contracts.IDefinitionCatalog _catalog;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions.Contracts",
            DefinitionsContracts,
            source);
    }

    [Fact]
    public async Task A_provider_adapter_reaching_its_own_modules_port_is_not_reported()
    {
        // The false positive that sinks a naive prefix rule. This assembly IS part of the Definitions
        // module; referencing the module's own port is internal, not a cross-module reach.
        const string source = """
            namespace Shokunin.Modules.Definitions.Persistence.Postgres
            {
                public class PgDefinitionStore
                {
                    private readonly Shokunin.Modules.Definitions.Domain.DefinitionPublisher _publisher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Modules.Definitions.Persistence.Postgres",
            "Shokunin.Modules.Definitions",
            DefinitionsInternals,
            source);
    }

    [Fact]
    public async Task A_non_module_assembly_reaching_module_internals_is_not_reported()
    {
        // The composition root wires modules by construction; it is out of this rule's jurisdiction.
        const string source = """
            namespace Shokunin.Host
            {
                public class Program
                {
                    private readonly Shokunin.Modules.Definitions.Domain.DefinitionPublisher _publisher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Host",
            "Shokunin.Modules.Definitions",
            DefinitionsInternals,
            source);
    }
}
```

- [ ] **Step 7: Run the analyzer tests**

- Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`
- Expected: PASS — the four new `SK0008` facts, the twelve identity facts, and every pre-existing `SK0001`-`SK0007` fact unchanged.

- [ ] **Step 8: Update the ArchLayers.txt comment**

`ArchLayers.txt` gains no rule line — `SK0008` is compiled logic, not a ruleset entry, and `SK0004`'s wildcarded layer patterns still need no edit. Only the comment block that claims the cross-module rule does not exist is now false. Replace this paragraph in `tools/analyzers/Shokunin.Analyzers/ArchLayers.txt`:

```
# The cross-module rule (a module may reference another only through its .Contracts assembly,
# never its internals) is deliberately NOT here. This repo has exactly one module and no
# .Contracts assembly exists yet, so that rule could never fire — a rule that cannot fail teaches
# people the rules are decorative. ModuleDiscovery.cs already excludes assemblies named
# "*.Contracts" from module registration, which is the convention anticipated but not yet built.
# The trigger for adding it is module number two; see docs/adr/0028-layer-dependency-analyzer.md.
```

with:

```
# The cross-module rule (a module may reference another only through its .Contracts assembly, never
# its internals) is SK0008, and it is not in this file: it is compiled logic in
# CrossModuleReferenceAnalyzer, because module identity is a naming fact rather than a configurable
# map. ADR-0028 named module number two as its trigger, and the Definitions module fired it. This
# file's wildcarded layer patterns needed no edit to cover that second module, which is the claim
# they were written to make.
```

- [ ] **Step 9: Build the whole solution with the new rule attached**

The real test of `SK0008` is not its unit tests, it is whether it stays silent across a solution that already contains four assemblies it could falsely accuse.

- Run: `dotnet build Shokunin.sln -maxcpucount:1`
- Expected: build succeeded, zero `SK0008` diagnostics.

If `SK0008` fires anywhere, read the message before touching the analyzer — a genuine cross-module reach introduced by Task 7 is exactly what it is for, and the fix is to move the type onto `Shokunin.Modules.Definitions.Contracts`.

- [ ] **Step 10: Commit**

```bash
git add tools/analyzers
git commit -m "feat(analyzers): SK0008 cross-module references go through Contracts"
```

---

## Task 9: ADR-0031, the docs, and the generated client

The decisions this slice settles — an immutable versioned catalog, soft deprecation, and the pin-for-life contract — are what Slice 2 builds directly on, and a decision Slice 2 depends on should not live only in a spec file. This task also regenerates the TypeScript client, without which CI's `codegen-drift` job fails the pull request.

**Files:**
- Create: `docs/adr/0031-definition-catalog.md`
- Modify: `docs/adr/0028-layer-dependency-analyzer.md`
- Modify: `ROADMAP.md`
- Modify: `NOTES.md`
- Modify: `CLAUDE.md`
- Modify: `tools/codegen/openapi.json` (generated)
- Modify: `clients/typescript/**` (generated)

**Interfaces:**
- Consumes: everything Tasks 1-8 built.
- Produces: no code.

- [ ] **Step 1: Write ADR-0031**

Create `docs/adr/0031-definition-catalog.md`, following the structure and register of the existing ADRs (read `docs/adr/0030-domain-minted-identity.md` first for the house style — status line, context, decision, consequences, and a dated notes section). It must record, each with its reasoning:

1. Definitions are immutable and versioned. No operation mutates stored text; update means a new version.
2. An entity pins the definition version it was created against and keeps running that pinned text for its whole life, never a later edit to the same definition id. This is the contract Slice 2 builds on.
3. Delete is soft deprecation. A deprecated version stops appearing in the default listing and cannot be pinned by new entities, and stays readable forever. A hard delete would strand pinned entities and fail at dispatch time, far from the delete that caused it.
4. Version assignment is arbitrated by the store's uniqueness constraint plus a bounded recompute-and-retry, never by a check-then-act pre-read. On Postgres that constraint is the composite `(Id, Version)` primary key; on Mongo it is the unique `(definitionId, version)` index. Record the deviation from the spec's "unique index" wording on the Postgres side, and why a composite key is the same constraint without a surrogate `SK0007` would forbid.
5. Publish is content-hash idempotent against the latest version, which is what stops the boot seeder minting a version on every process start.
6. The port lives in the service, not the engine (ADR-0001). Record the cost explicitly: Slice 2 needs a narrow read-only `IDefinitionResolver` in the engine, implemented in this module over this catalog.
7. `Text` travels the wire as a string rather than a `JsonElement?`, which sidesteps the generated client's `void | null` defect — not by luck, but because the catalog genuinely stores verbatim bytes.

- [ ] **Step 2: Note the fired trigger in ADR-0028**

Append a dated note to `docs/adr/0028-layer-dependency-analyzer.md` recording that its stated trigger fired: the Definitions module is assembly number two, `SK0008` landed in the same slice as ADR-0028 said it should, and it is compiled logic rather than an `ArchLayers.txt` line because module identity is a naming fact, not a configurable map. Note also that `ArchLayers.txt` needed no rule change to cover a second module, which is the claim its wildcarded patterns were written to make and this slice is the first to test.

- [ ] **Step 3: Correct issue #24**

The roadmap predicts that Slice 1's `GET /v1/definitions` is the first endpoint to hit the `FastEndpoints.Swagger` `NotSupportedException`. It is not: that exception needs a request DTO with zero public properties, and `ListDefinitionsRequest` has two. Update the issue rather than adding an unnecessary `ExcludeFromDescription()`.

```bash
gh issue comment 24 --body "Slice 1's GET /v1/definitions does not hit this: the NotSupportedException requires a request DTO with ZERO public properties, and ListDefinitionsRequest carries type and includeDeprecated. The trap is still real, it just has not been hit yet — the next parameterless GET is the one to watch."
```

- [ ] **Step 4: Update ROADMAP.md**

Mark Slice 1 complete in the service-phase arc, in the register the Slice 0 and Slice 0.5 entries already use: what shipped, what it cost, and what the next slice inherits. Carry forward, at minimum:

1. The model-drift gate landed at the front of the slice, as the "carried into slices 1-4" item said it should, and now covers three contexts. Move that item out of the open list.
2. The `Text`-as-string decision means the generated-client `void | null` item is unchanged but does not affect this slice's endpoints.
3. Slice 2 still inherits the unsolved not-found problem on `GET /v1/entities/{id}` — this slice did not solve it, because the catalog's stores return `Result` rather than throwing provider exceptions, so it never faced the question.
4. The statechart runtime is still single-definition. Slice 2's "definition resolution" is larger than one sentence suggests, and this catalog is only half of what it needs.
5. `SK0008` landed; ADR-0028's gap is closed.

- [ ] **Step 5: Update NOTES.md and CLAUDE.md**

`NOTES.md` gains the new host-wiring line: a Postgres host now calls `AddDefinitionsPostgresPersistence(connectionString)` alongside `AddTriagePostgresPersistence(connectionString)`, and a Mongo host would call `AddDefinitionsMongoPersistence()`. Neither definitions persistence assembly contains an `IModule`.

`CLAUDE.md` gains, in the "Where things live" and progressive-disclosure sections: the Definitions module and its three sibling assemblies, `SK0008` in the analyzer list, `EfModelDriftGate` as the thing that makes a missing migration fail loudly, and ADR-0031 in the ADR count. Keep every line one paragraph per line.

- [ ] **Step 6: Regenerate the client**

`Program.cs` reads its connection string eagerly and runs every schema initializer before serving, so this needs a live Postgres.

```bash
docker compose up -d
bun run codegen
```

Confirm the five new paths appear in `tools/codegen/openapi.json`, and that `definitionText` is typed as `string` in the generated TypeScript rather than `void | null`.

- [ ] **Step 7: Run the full suite**

The one command that proves the slice.

- Run: `dotnet test Shokunin.sln -maxcpucount:1`
- Expected: PASS, every project.
- Run: `dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1`
- Expected: PASS.

The `-maxcpucount:1` is load-bearing, not cosmetic: without it the engine's Mongo-backed tests and the service's `SkeletonAppFactory`-backed integration tests contend and occasionally miss a bounded poll deadline. Do not report a failure from a run that omitted it.

- [ ] **Step 8: Commit and open the pull request**

```bash
git add docs ROADMAP.md NOTES.md CLAUDE.md tools/codegen clients/typescript
git commit -m "docs(definitions): ADR-0031, roadmap, and the regenerated client"
git push -u origin feat/definition-catalog
gh pr create --title "feat(definitions): definition catalog (Slice 1)" --body-file pr-body.md
```

`main` is protection-locked, so the work lands through the pull request. Write `pr-body.md` first, in the register the earlier slice PRs use — read `gh pr view 27 --json body` for the house style — covering what shipped, what was found on the way, and what Slice 2 inherits. Delete the file after the pull request is open; it is not a repository artifact.

---

## Notes for the executor

**The order matters, and only in two places.** Task 1 must precede Task 4, because Task 4's migration is the one whose absence the gate exists to catch. Task 2 must precede everything after it. Tasks 4 and 5 are otherwise independent of Task 8, and Task 8 can be pulled forward if the assembly graph is already in place.

**Three things in this plan are marked uncertain, and each has a written fallback.** The EF 8 differ namespaces (Task 1 Step 1), the FastEndpoints arbitrary-status sender (Task 6 Step 1), and the analyzer harness's `AdditionalProjects` shape (Task 8 Step 6). Each says what to do if the expectation is wrong. None of them is a reason to weaken a test.

**Docker must be running** for every task from 4 onward: Testcontainers for Postgres, EphemeralMongo for Mongo.

**No new bounded polls exist in this slice.** Every integration test here asserts on a completed HTTP response, so nothing needs `TestTimeouts.ToFinish(...)`. If a later change adds a poll, `CLAUDE.md`'s classification rule governs which waits scale and which must not.
