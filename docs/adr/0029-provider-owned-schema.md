# 29. Schema is owned by the assembly that owns the data, and applied at boot through `ISchemaInitializer`

Status: accepted

## Context

Until this slice, every table in this system came from one line: `Database.EnsureCreated()` in `service/src/Shokunin.Host/Program.cs`, run pre-`Build()` against a hand-constructed `StatechartDbContext`. `StatechartDbContext`'s own remarks already named the constraint — it "only creates schema objects the first time a given physical database is seen." Once a database exists, a later call against it is a no-op, even against a schema that is missing a table the model now declares.

That is not an inconvenience to work around at deploy time. It is a fake-green machine. Add a table to the model, and every already-booted database silently never receives it, while every test in the repo passes — because every test fixture mints a fresh, uniquely-named database, which is exactly the one case where `EnsureCreated` does fire. The suite proves the schema is right on databases that have never existed before, and says nothing at all about the databases the system actually runs on.

**This was not a hypothetical, and it fired inside this very slice.** Task 4 split `triage_decisions` out of `StatechartDbContext` into its own `TriageDbContext` and wired the obvious second `EnsureCreated()` call for it. The table was never created. Nothing threw, nothing logged, no migration reported a failure — the second context pointed at the same physical database the first had already initialized, so its `EnsureCreated` returned false and did nothing. The defect surfaced only downstream and indirectly: `TriageWorkflowTests` and `InProcessKataLauncherTests` hung with the workflow parked at status `"Runnable"` instead of reaching `"Complete"`, because the step writing a triage decision was failing into workflow-core's retry loop against a table that did not exist. A schema mechanism whose failure mode is a hung workflow two layers away is the strongest argument this ADR has.

Two further gaps came with it.

**The engine owned a module's schema.** `engine/src/Shokunin.Persistence.EntityFramework/StatechartDbContext.cs` mapped `TriageDecisionRow` and configured the `triage_decisions` table. ADR-0021 splits module persistence into per-provider assemblies from a module's first day precisely so a module's data does not end up declared by something above it; the schema half of that split was never made, so the engine declared a table for types it deliberately never references.

**Mongo had no schema step at all, and no indexes.** `AddMongoPersistence` registered a client, a database handle, and `MongoEntityStore`; collections appeared implicitly on first write and `CreateIndex` appeared nowhere in `engine/src` or `service/src`. The missing-table problem does not exist on a document store, but the missing-index problem arrives intact by a different route — and an index that was never created protects nothing while every test still passes, which is the same fake-green shape in different clothing.

## Decision

**Schema is owned by the assembly that owns the data.** Each provider adapter creates and migrates its own tables, collections, and indexes. No assembly declares another's schema. `TriageDecisionRow`, its mapping, and its migrations moved out of `Shokunin.Persistence.EntityFramework` and into `Shokunin.Modules.Workflows.Persistence.Postgres`, where the module's other persistence code already lived.

**The port is `ISchemaInitializer`, and it is deliberately not shaped like a migration runner.** One method, `Task Initialize(CancellationToken ct)` — *make this store ready*. "Apply ordered migrations against a history table" is an EF concept; forcing Mongo into it would mean inventing a migrations collection to satisfy an abstraction rather than to meet a need, and a fake history collection that nothing reads is worse than no abstraction at all. Each provider satisfies the port in its own idiom: `EfSchemaInitializer<TContext>` calls `MigrateAsync`, the Mongo initializers ensure indexes. The host asks only the question both can answer.

**One `DbContext` per assembly that owns tables, each with its own migrations history table.**

| Context | Assembly | Tables | History table |
|---|---|---|---|
| `StatechartDbContext` | `Shokunin.Persistence.EntityFramework` | `entities`, `transition_log` | `__ef_history_statecharts` |
| `TriageDbContext` | `Shokunin.Modules.Workflows.Persistence.Postgres` | `triage_decisions` | `__ef_history_workflows` |

Separate history tables are not cosmetic. Two contexts sharing one `__EFMigrationsHistory` would each read the other's applied-migration rows as its own, so each migrator would believe migrations it has never run were already applied, and skip them. The coordinates every call site must agree on — history table, migrations assembly, probe table — are constants on `StatechartSchema` and `TriageSchema` rather than string literals repeated across registration, design-time factory, and test fixture.

workflow-core's own tables are untouched. It migrates itself through `UsePostgreSQL(canCreateDB: true, canMigrateDB: true)` and keeps its own history, exactly as before. Two schema regimes coexist in this process by design — that is the same provider-owns-its-schema principle this ADR generalizes, not a seam to reconcile.

**A pre-migrations database is stamped with a baseline, not discarded.** Microsoft's guidance is explicit that `EnsureCreatedAsync` "bypasses Migrations to create the schema, which causes `MigrateAsync` to fail" — pointed at such a database, `Migrate` tries to create tables that already exist and errors out. Every database this repo has ever booted is in precisely that state: real tables, no history table. `EfSchemaInitializer` detects it — no history table present, and the context's probe table present, asked of Postgres directly via `to_regclass`, which returns null for an unknown relation rather than throwing — and writes the first migration's history row before migrating. The database is then indistinguishable from one that was created by migrations all along.

**`MigrateAsync` is called with no surrounding transaction and no `ExecutionStrategy` wrapper.** On EF Core 9 and later an outer transaction prevents the migration lock from being acquired and raises `MigrationsUserTransactionWarning`; on EF Core 8 there is no lock to protect and the caller serializes initializers instead. Either way, wrapping the call is wrong, so no future reader should add it back as a robustness improvement.

**Initialization moved to after `builder.Build()` and before `app.Run()`, resolved from a DI scope.** `EnsureCreated` ran pre-`Build()` on a hand-built context because it had no container to resolve from; a set of DI-registered `ISchemaInitializer`s cannot run there. The new position preserves the ordering property the old one had: it is deterministic and completes ahead of every `IHostedService`, including `WorkflowsInitializer`, which starts the workflow host.

**The whole initializer loop runs inside one Postgres advisory-lock lease.** EF Core 8 has no migration lock — that arrived in EF Core 9 — so nothing in the framework stops two pods from applying the same DDL concurrently. The host acquires a single well-known lock key for the duration of the loop, with a 30-second acquisition timeout, so a pod that cannot get the lease fails to start rather than starting unmigrated.

**Mongo needs no lock, no history, and no baseline.** `createIndexes` is idempotent and serialized server-side, so concurrent pods are safe by construction; wrapping the Mongo initializers in a lease would add a failure mode to solve a problem they do not have. There is no history collection because there is nothing to reconcile — `Initialize` ensures indexes, and that is the whole implementation.

**The Mongo transition-log index is keyed `(EntityId, Seq)`, not `(EntityId, RowId)`.** It serves `MongoEntityStore`'s actual read path — `Filter.Eq(r => r.EntityId)` with `SortBy(r => r.Seq)`. `RowId` is a store-owned EF column with no Mongo counterpart; `TransitionRecord` has no such field. Indexing it would not be an error, which is exactly the danger: Mongo accepts an index on a field no document has, and the result is an index that is silently never used while the read it was meant to serve keeps doing a collection scan. The element names are PascalCase because `TransitionRecord` is still mapped directly by the driver; `triage_decisions` is keyed on the lower-case `createdUtc` its explicit document type establishes. The casing difference between the two is correct, not a typo.

**`MongoTriageDecisionStore` now translates through an explicit `TriageDecisionDocument`.** It previously mapped the domain type `TriageDecision` directly, which made the domain class the persistence schema — a property rename would silently orphan every stored document rather than failing. `TriageDecisionDocument` carries explicit `[BsonElement]` names and is translated to and from `TriageDecision` the way `PgTriageDecisionStore` translates through `TriageDecisionRow`. The port, the domain type, and `TriageDecisionStoreContractTests` are unchanged: this is a persistence-shape change behind an unchanged contract, which is what the shared contract test exists to make safe.

**`EnsureCreated` is deleted everywhere, including in test fixtures.** A fixture that builds schema by `EnsureCreated` while production runs migrations proves a schema production never receives — the same fake-green shape this ADR exists to remove. Every fixture in `engine/tests/Shokunin.Persistence.Postgres.Tests`, `engine/tests/Shokunin.Statecharts.Durable.Tests`, and `service/tests/Shokunin.IntegrationTests` now builds its schema through the real initializer and the real migrations. The single deliberate exception is inside `EfSchemaInitializerTests`, which calls `EnsureCreatedAsync` on purpose to manufacture the pre-migrations database the stamping path exists to upgrade.

### The EF Core version, and the evidence for staying on 8

The design left the concurrency mechanism to a spike rather than deciding it on paper: EF Core 10 brings a built-in migration lock and `has-pending-model-changes`, both of which would have been free. Task 1 ran the bump and rejected it. The finding is recorded in full at `docs/superpowers/plans/reports/2026-08-23-ef10-spike.md`.

**The blocking evidence is deterministic and independent of any timing.** `WorkflowCore.Persistence.PostgreSQL 3.14.0` pulls `WorkflowCore.Persistence.EntityFramework 3.14.0` and `Microsoft.EntityFrameworkCore 8.0.17` into this same process, and central package management unifies the graph upward, so bumping our own pins bumps what workflow-core loads. Bumping to `Microsoft.EntityFrameworkCore 10.0.11` failed `dotnet restore` outright with `NU1605` in two test projects: `Directory.Packages.props` pins `Microsoft.Extensions.Logging` at `9.0.0`, and EF 10 requires `>= 10.0.11`. A hard version-range conflict, not a race and not a flake — the solution cannot restore under those pins, full stop. That alone forces EF 8.

**A `TriageWorkflowTests` runtime failure was also observed during the spike, and it is not part of this decision.** Three of three failed with an `AggregateException` wrapping a `NullReferenceException` from `WorkflowCore.Services.BackgroundTasks.QueueConsumer.Stop()`. That signature matches a pre-existing, already-documented workflow-core teardown race that `WorkflowsInitializer.StopAsync` and `SkeletonAppFactory.DisposeAsync` both name and mitigate. The spike did not establish whether EF 10 caused it or merely perturbed timing around it, and it was explicitly calibrated during review. It is recorded as signal, not as proof that EF 10 breaks workflow-core, and it should not be restated as such.

The pins therefore stay at EF Core 8.0.17 / `Npgsql.EntityFrameworkCore.PostgreSQL` 8.0.11 / `Npgsql` 8.0.7, aligned with workflow-core's own transitive graph, and the migration lock is supplied by `Shokunin.Locking`'s substrate instead of by EF.

### Two traps recorded so they are not "cleaned up"

**The schema lock provider's variable must stay declared as `Medallion.Threading.IDistributedLockProvider`.** Through the interface, `CreateLock(name)` resolves to Medallion's interface implementation, which builds a `PostgresAdvisoryLockKey` with hashing enabled, so a descriptive name of any length is accepted. Declaring the variable as `var`, or as the concrete `PostgresDistributedSynchronizationProvider`, binds `CreateLock` to the concrete overload, which does not hash and rejects any name longer than Postgres's raw advisory-key limit. `SchemaBootstrap.LockName` is well past that limit, so what looks like a harmless type-annotation cleanup compiles fine and throws at host startup. A comment at the declaration says so in place.

**The Mongo `(EntityId, Seq)` key is the same species of trap**, described above: changing it to mirror the EF index would not fail, would not warn, and would leave a permanently unused index behind. One trap fails far from the edit; the other does not fail at all. Both are why they are written down here rather than left to be rediscovered.

### The lock provider is constructed directly, not through `AddPostgresLocking`

The host builds `PostgresDistributedSynchronizationProvider` by hand for this one well-known key rather than calling `PostgresLockingRegistration.AddPostgresLocking(...)`. That method also registers `WorkflowCore.Interface.IDistributedLockProvider`, which would repoint workflow-core's own host-level lock at Postgres — a behavior change to the workflow engine, inside a slice about schema. Wiring the unified lock substrate (ADR-0025) into the host is deliberate future work, and doing it as a side effect of a schema change is how a behavior change gets shipped without anyone reviewing it as one.

## Consequences

The composition root no longer knows what tables exist. It resolves whatever `ISchemaInitializer`s the referenced provider assemblies registered and runs them, so adding a module means adding an assembly and its registration, not editing the host's schema code. Slice 1's `DefinitionsDbContext` lands on this regime without changing anything established here — which was the point, since the definition catalog's entire safety mechanism is a unique `(id, version)` index that the old `EnsureCreated` path could never have created on an existing database.

Adding a table is now a migration, not a model edit. That is more ceremony than editing `OnModelCreating` and trusting the next boot, and it is the whole value: the ceremony is what makes the change visible in review and applied on databases that already exist.

ADR-0021's one-store invariant is unchanged. Two EF contexts point at the same physical database, and `OneStoreInvariantTests` continues to prove that the host resolves one provider's stores and only one. ADR-0021 gains a dated note recording that the module-store split now extends to schema.

The cost is real and accepted: every Postgres test fixture pays migration time instead of `EnsureCreated` time, and a schema change now requires generating a migration in the right assembly — which is a place to get it wrong, guarded only by review until model-drift detection becomes possible.

## Enforced by

`EfSchemaInitializerTests` (`engine/tests/Shokunin.Persistence.Postgres.Tests/EfSchemaInitializerTests.cs`) covers the three states a database can be in: empty (migrations apply, no rows), created by `EnsureCreated` (stamped, then migrated, with the pre-existing row still readable afterward), and already current (a second `Initialize` leaves no pending migrations).

**`Initialize_stamps_and_migrates_a_database_created_by_EnsureCreated` is the only coverage the stamping path will ever have**, because every other fixture in the repo starts from an empty database where migrations simply run. Treat it the way CLAUDE.md treats the other behavior-asserting safety tests: if it is weakened or deleted, nothing else in the suite will notice that upgrading an existing database is broken.

`MongoSchemaInitializerTests` (`service/tests/Shokunin.IntegrationTests/MongoSchemaInitializerTests.cs`) asserts the `createdUtc` index exists after `Initialize` and that a second `Initialize` leaves exactly one index of that name — the idempotence the no-lock decision rests on.

`SchemaBootstrapTests` (`service/tests/Shokunin.IntegrationTests/SchemaBootstrapTests.cs`) boots the real composed host and asserts both contexts have applied migrations and none pending. **Its limits should be stated plainly: it asserts the outcome, not the mechanism.** It would have passed before the DI-resolved loop landed, because an earlier commit in this slice had already replaced `EnsureCreated` with hand-built initializers running the same real migrations. Nothing in this suite went red-to-green to prove the DI resolution specifically works; two independent readers reached that conclusion separately, and it is recorded here rather than left implied.

`TriageDecisionStoreContractTests` runs unchanged against both providers, proving the Mongo document-type retrofit and the `PgTriageDecisionStore` context move are invisible to the port. `OneStoreInvariantTests` runs unchanged, proving two contexts against one database is still one store. `TriageWorkflowTests` and `InProcessKataLauncherTests` reaching `"Complete"` are, in retrospect, the tests that caught the Task 4 defect, and they keep that role.

## Open edges

**The migration lease's serialization across concurrent pods is untested.** The underlying lock primitive is proven — `Shokunin.Locking.Postgres.Tests` exercises mutual exclusion against a real Postgres — but no test in this repo starts two hosts racing for the schema lease against one database and asserts that exactly one runs the DDL. The lease is a reasoned application of a proven primitive, not a verified property of this system, and it is recorded as a gap rather than dressed up as a guarantee.

**Automated model-drift detection is deferred until an EF upgrade becomes possible.** `dotnet ef migrations has-pending-model-changes` arrived in EF Core 9; on EF Core 8.0.17 the command does not exist, so the CI job the design planned — the same shape as `codegen-drift`, applied to schema — cannot be written. No such job ships. Until the `NU1605` conflict above is resolvable and the pins can move, the only thing standing between a model edit and a missing migration is review. That is a weaker gate than this repo prefers, and naming it is the point: the trigger for adding the job is the EF upgrade, and it should land in the same change.

**`EntityInstance` and `TransitionRecord` are still mapped directly as Mongo documents.** `TriageDecision` was retrofitted to an explicit document type in this slice; these two were not, so the codebase is deliberately inconsistent on this point rather than uniformly right. They are engine types on the statechart hot path, and changing their stored shape is a data migration rather than a schema one — a different kind of change, needing a different plan, and not one to smuggle into a slice about schema. The wart is real and is recorded as such.

**No SQLite adapter, and no operator-driven migration entrypoint.** Migrations run automatically at startup in every pod, matching what workflow-core already does in this same process. A deployment-time step — a CLI entrypoint or an init container — is the documented alternative if operational reality later demands one, and moving to it would not change anything in this ADR except where `Initialize` is called from.
