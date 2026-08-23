# Provider-owned schema (Slice 0.5) — design

- **Date:** 2026-08-23
- **Status:** Implemented. Where this design and `docs/adr/0029-provider-owned-schema.md` differ, the ADR records what actually shipped — most importantly, the EF Core 10 bump in decision 4 was run as a spike and rejected, so the repo stays on EF Core 8.0.17 with a Medallion Postgres advisory-lock lease around the initializer loop.
- **Follows:** Slice 0 (request pipeline chassis, `e1be784`)
- **Precedes:** Slice 1 (definition catalog, `2026-08-23-definition-catalog-design.md`)

## Why this slice exists

Slice 1 was designed first, and designing it surfaced a defect underneath it. The definition catalog arbitrates concurrent publishes with a unique `(id, version)` index — a deliberate choice over check-then-act, which races. That index is the entire safety mechanism. This repo has no way to create it on a database that already exists.

Three facts, each verified against the code rather than recalled:

**`EnsureCreated()` cannot add a table to an existing database.** Schema comes from a single `Database.EnsureCreated()` call at `service/src/Shokunin.Host/Program.cs:45`, and `StatechartDbContext`'s own remarks state the constraint: it "only creates schema objects the first time a given physical database is seen." Add a `definitions` table to the model and every already-booted database silently never receives it — nor its unique index. Every test would still pass, because every test fixture spins up a fresh, uniquely-named database where `EnsureCreated` does fire. The safety property would be fake-green on the one guarantee the catalog exists to provide.

**The engine owns a module's schema.** `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs` maps `TriageDecisionRow` and configures the `triage_decisions` table. Its remarks correctly note the engine never references the module's *types*; it nonetheless owns the module's *schema*. ADR-0021 splits module persistence into per-provider adapter assemblies from a module's first day precisely so this does not happen, and the schema half was never split.

**Mongo has no schema step at all, and no indexes.** `MongoPersistenceRegistration.AddMongoPersistence` registers a client, a database handle, and `MongoEntityStore`. Collections are created implicitly on first write. `grep -rn "CreateIndex" engine/src service/src` returns nothing. The table-creation problem therefore does not exist on Mongo — but the missing-index problem arrives intact by a different route, and a unique index that was never created protects nothing while every test still passes.

## Decisions

1. **Schema is owned by the assembly that owns the data.** Each provider adapter creates and migrates its own tables, collections, and indexes. No assembly declares another's schema.
2. **The port is `ISchemaInitializer`, not a migration runner.** One method, `Task Initialize(CancellationToken ct)` — *make this store ready*. "Ordered migrations with a history table" is an EF concept; forcing Mongo into it would mean inventing a fake migrations collection to satisfy an abstraction. Each provider satisfies the port in its own idiom: EF calls `MigrateAsync()`, Mongo ensures indexes.
3. **Migrations run automatically at startup, in every pod.** This matches what workflow-core already does in this same process (`UsePostgreSQL(canCreateDB: true, canMigrateDB: true)`), so provider-owned runtime migration is the existing pattern here rather than a new one.
4. **How concurrent migrations are serialized is decided by a spike, not by this document.** Something must serialize the DDL, because EF Core 8 has no migration lock — Microsoft Learn on pre-9 behavior: "if multiple instances of your application are running, both applications could attempt to apply the migration concurrently and fail (or worse, cause data corruption)." Two candidates, and the spike picks between them on evidence. **Upgrading to EF Core 10** brings migration locking and `has-pending-model-changes` for free, but `dotnet list package --include-transitive` shows `WorkflowCore.Persistence.PostgreSQL 3.14.0` pulling `WorkflowCore.Persistence.EntityFramework 3.14.0` and `Microsoft.EntityFrameworkCore 8.0.17` into this same process — the pin comment in `Directory.Packages.props` exists to keep our `DbContext` on workflow-core's own graph. Bumping unifies the graph upward and runs workflow-core's provider against an EF it was never compiled against, across two majors of breaking changes, with a runtime `MissingMethodException` as the failure mode inside a library CLAUDE.md forbids forking. **Staying on EF 8 and wrapping each initializer in a `Shokunin.Locking` lease** touches nothing workflow-core depends on and uses a substrate ADR-0025 already landed and proved on both providers. Task 1 of the implementation plan runs the bump and decides.
5. **Existing `EnsureCreated`-shaped databases are migrated, not discarded.** A baseline migration is stamped into history when a database has tables but no `__EFMigrationsHistory`.
6. **Mongo documents are translated through explicit document types.** `MongoTriageDecisionStore` currently maps the domain type `TriageDecision` directly as the stored document, while the Postgres side translates through `TriageDecisionRow`. The domain class is therefore the persistence schema, and a property rename silently orphans stored documents. Retrofitted in this slice.
7. **`TriageDecision` stays.** It is superseded as *the worked example of a module-shaped store*, which the definition catalog takes over. It is not superseded as the sink for `TriageWorkflowTests`' double-routing regression guard, which asserts the untaken branch's decision never landed. That assertion needs an observable outside the engine's own document; CLAUDE.md is explicit that the branching safety claims must be proven by observable behavior "because a green suite here has shipped a fake-green before." It is deleted when a real workload replaces the toy triage/kata workflow, not in a slice about schema.

## Architecture

```mermaid
flowchart TD
    subgraph engine["engine/src"]
        ABS["Shokunin.Persistence.Abstractions<br/><b>ISchemaInitializer</b>"]
        EF["Shokunin.Persistence.EntityFramework<br/>StatechartDbContext<br/>entities, transition_log"]
        MG["Shokunin.Persistence.Mongo<br/>entity + transition indexes"]
    end
    subgraph service["service/src"]
        WPG["Modules.Workflows.Persistence.Postgres<br/>TriageDbContext<br/>triage_decisions"]
        WMG["Modules.Workflows.Persistence.Mongo<br/>TriageDecisionDocument"]
        HOST["Shokunin.Host<br/>runs every registered initializer"]
    end
    EF -.implements.-> ABS
    MG -.implements.-> ABS
    WPG -.implements.-> ABS
    WMG -.implements.-> ABS
    HOST --> ABS
```

`ISchemaInitializer` gets a new, deliberately tiny `engine/src/Shokunin.Persistence.Abstractions`. It cannot live in `Shokunin.SharedKernel` — that is under `service/`, and the engine must not reference the service (ADR-0001). It does not belong in `Shokunin.Statecharts` either, because schema readiness is not a statechart concern.

### Contexts

One `DbContext` per assembly that owns tables, each with its own `MigrationsHistoryTable` so they do not contend over a shared `__EFMigrationsHistory`:

| Context | Assembly | Tables | History table |
|---|---|---|---|
| `StatechartDbContext` | `Shokunin.Persistence.EntityFramework` | `entities`, `transition_log` | `__ef_history_statecharts` |
| `TriageDbContext` | `Shokunin.Modules.Workflows.Persistence.Postgres` | `triage_decisions` | `__ef_history_workflows` |

workflow-core's own tables are untouched: it migrates itself through `UsePostgreSQL(canCreateDB: true, canMigrateDB: true)` and keeps its own history. That call stays exactly as it is.

Slice 1 adds a third, `DefinitionsDbContext` in `Shokunin.Modules.Definitions.Persistence.Postgres`, with no change to anything established here.

### Startup sequencing

`EnsureCreated()` today runs *before* `builder.Build()`, on a hand-built context, with no DI container available. A set of DI-resolved `ISchemaInitializer`s cannot run there.

Initialization therefore moves to after `builder.Build()` and before `app.Run()`, resolved in a scope and awaited. That point is deterministic and ordered ahead of every `IHostedService` — including `WorkflowsInitializer`, which starts the workflow host — which preserves the ordering guarantee `EnsureCreated` had by running pre-`Build()`.

## The EF Core 10 bump, and why it is a spike rather than a decision

`Directory.Packages.props` would move `Microsoft.EntityFrameworkCore`, `Npgsql.EntityFrameworkCore.PostgreSQL`, and `Npgsql` to 10.x.

**The blocking question is workflow-core, not our own code.** Its EF-based Postgres persistence provider is in this process and was compiled against EF Core 8. Central package management unifies the graph, so bumping our pins bumps what workflow-core loads. Whether that works is an empirical question, and the answer decides the mechanism: green means EF 10 and its built-in lock, red means EF 8 and a `Shokunin.Locking` lease around each initializer. Everything else in this design is identical either way — only the mechanism paragraph and the CI job change.

What the bump buys, if it survives:

- **Migration locking.** `Migrate()`/`MigrateAsync()` acquire a database-wide lock for the duration, which is what makes automatic startup migration safe across pods.
- **Pending-model-changes detection.** EF 9+ throws when the model has drifted from the last migration, and `dotnet ef migrations has-pending-model-changes` makes that a CI check — the same shape as the existing `codegen-drift` job, guarding against the same class of drifted-artifact defect.

What it risks, and what must go green to prove it:

- `JObjectValueConverter` and the `text`-typed `JObject` columns.
- `EfEntityStore`'s concurrency fence (`ConcurrentCreateTests`, `PostgresEntityStoreTests`).
- The `Shokunin.Locking.Postgres` suite, which shares the Npgsql dependency.
- The full `Shokunin.Statecharts.Durable.Tests` suite, which is the most timing-sensitive in the repo.

One constraint the upgrade imposes: **wrapping `MigrateAsync` in an explicit transaction is no longer supported** and throws `MigrationsUserTransactionWarning`, because an outer transaction prevents the lock from being acquired. Initializer implementations must call `MigrateAsync` directly, with no surrounding transaction or `ExecutionStrategy` wrapper.

## Baseline migration and history stamping

Microsoft Learn: "Don't call `EnsureCreatedAsync()` before `MigrateAsync()`. `EnsureCreatedAsync()` bypasses Migrations to create the schema, which causes `MigrateAsync()` to fail."

Every database this repo has ever booted is in exactly that state — it has `entities` and `transition_log`, and no history table. Pointing `Migrate()` at one makes it attempt to create tables that already exist, and it fails.

The transition, per context:

1. Generate an `InitialCreate` migration whose `Up()` produces byte-for-byte what `EnsureCreated()` produces today.
2. On `Initialize`, if there are no applied migrations *and* that context's tables already exist, insert the baseline row into the history table before migrating. The database is then indistinguishable from one created by migrations.
3. Migrate normally.

The detection is real logic and gets a real test: create a database using the pre-slice `EnsureCreated` path, run the initializer against it, and assert it migrates cleanly and the data survives. Without that test this path is exercised by nothing, since every other fixture starts from an empty database.

## Mongo

Mongo needs no baseline and no history — there is nothing to reconcile. Its `Initialize` ensures indexes, and that is the whole implementation.

Indexes created in this slice, closing the parity gap with what the EF model already declares:

| Collection | Index | Why |
|---|---|---|
| `transition_log` | `(EntityId, Seq)` | Serves `MongoEntityStore`'s actual read path, `Filter.Eq(r => r.EntityId)` with `SortBy(r => r.Seq)` |
| `triage_decisions` | `createdUtc` | Mirrors the EF index; `All()` sorts on it explicitly |

**The two rows use different casing, and that is correct, not a typo.** `transition_log` stores `TransitionRecord` mapped directly by the driver, so its elements are PascalCase — and it is keyed on `Seq`, not on the `RowId` the EF model uses, because `RowId` is a store-owned EF column that has no Mongo counterpart. Indexing a field that does not exist is not an error; it is simply an index nothing ever uses. `triage_decisions` is keyed on the lower-case element name the document-type retrofit below establishes, because that retrofit lands in this same slice.

Retrofitting `EntityInstance` and `TransitionRecord` to explicit document types is the same latent wart and is deliberately **not** in this slice: those are engine types on the statechart hot path, and changing their stored shape is a data migration rather than a schema one.

Two asymmetries against Postgres, recorded here so nobody "simplifies" them away later:

- **Mongo needs no lock.** `createIndexes` is idempotent and serialized server-side, so concurrent pods are safe by construction. The EF 10 bump buys locking for the Postgres side only; wrapping the Mongo initializer in a distributed lease would add a failure mode to solve a problem it does not have.
- **A changed index is Mongo's breaking migration.** Recreating an index with the same name but different options throws `IndexOptionsConflict` rather than updating in place. This is the one case where a Mongo initializer needs deliberate handling rather than fire-and-forget, and the first person to change an index definition will meet it.

### The document-type retrofit

`MongoTriageDecisionStore` gains a `TriageDecisionDocument` with explicit `[BsonElement]` names, and translates to and from `TriageDecision` the way `PgTriageDecisionStore` translates through `TriageDecisionRow`. The port, the domain type, and `TriageDecisionStoreContractTests` are all unchanged — this is a persistence-shape change behind an unchanged contract, which is exactly what the shared contract test exists to let us make safely.

## What moves

| Thing | From | To |
|---|---|---|
| `TriageDecisionRow` + its `OnModelCreating` block | `Shokunin.Persistence.EntityFramework` | `Shokunin.Modules.Workflows.Persistence.Postgres` |
| `TriageDecisions` `DbSet` | `StatechartDbContext` | new `TriageDbContext` |
| Schema creation | `Program.cs` `EnsureCreated()` | registered `ISchemaInitializer`s |

`PgTriageDecisionStore` rebinds from `StatechartDbContext` to `TriageDbContext`. Both contexts point at the same physical database, so ADR-0021's one-store invariant holds unchanged — and `OneStoreInvariantTests` continues to prove it.

## Testing

- **`EnsureCreated` is deleted everywhere, including test fixtures.** A fixture on `EnsureCreated` while production runs migrations proves a schema production never gets — the same fake-green shape this slice exists to remove. Every fixture in `engine/tests/Shokunin.Persistence.Postgres.Tests`, `engine/tests/Shokunin.Statecharts.Durable.Tests`, and `service/tests/Shokunin.IntegrationTests` switches to the initializer.
- **A migration-from-`EnsureCreated` test**, described above, is the only coverage the stamping path will ever have.
- **A Mongo index-existence test** asserting the indexes are present after `Initialize`, and that a second `Initialize` is a no-op.
- **`TriageDecisionStoreContractTests` runs unchanged** against both providers, proving the document retrofit and the context move are invisible to the port.
- **`OneStoreInvariantTests` runs unchanged**, proving two contexts against one database is still one store.
- Full suite: `dotnet test Shokunin.sln -maxcpucount:1`.

## CI

A new job, alongside `build-test`, `codegen-drift`, and `commit-lint`: `dotnet ef migrations has-pending-model-changes` per context, failing the build when a model has drifted from its migrations. Same guarantee as `codegen-drift`, applied to schema.

## Out of scope

- The definition catalog itself, including the `definitions` table and its unique `(id, version)` index. That is Slice 1, and it lands on this regime rather than inventing it.
- `SK0007`, the cross-module analyzer rule. Its trigger is module number two, which Slice 1 creates.
- An explicit operator-driven migration workflow (a CLI entrypoint or init container). Decision 3 chose startup migration; a deployment-time step is the documented alternative if operational reality later demands it.
- Deleting `TriageDecision`. See decision 7.

## Risks

**The EF 10 upgrade is the largest single risk in this slice**, and it is not confined to migrations — it touches the entity store, the value converter, the lock adapter, the timing-sensitive durable suite, and above all workflow-core's own EF persistence provider. It is therefore quarantined into Task 1 as a go/no-go spike with a fully specified fallback, rather than left as a risk spread across the slice. Nothing else here depends on the outcome. The failure mode to watch for specifically is a runtime `MissingMethodException` or `TypeLoadException` raised from inside workflow-core rather than a build error, so the spike's exit criteria must include actually exercising workflow-core's Postgres persistence end to end, not merely compiling.

**The stamping path is exercised by exactly one test.** If that test is weakened or deleted, nothing else in the suite will notice that upgrading an existing database is broken, because every other fixture starts empty. Treat it the way `CLAUDE.md` treats the other behavior-asserting safety tests.

**Two schema regimes coexist within the process by design** — workflow-core migrates its own tables through its own mechanism, and always has. That is not a defect to reconcile; it is the same provider-owns-its-schema principle this slice generalizes.
