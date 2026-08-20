# Persistence provider rework — the engine goes provider-agnostic, Mongo becomes an adapter, Postgres joins (Plan 1.5)

Status: draft for review
Date: 2026-08-20
Author: Satish (with Bob)

## Context and thesis

The statechart durability work (the design at `2026-08-20-statechart-bpm-runtime-design.md`, Plan 2 of that slice) needs a durable persistence backend to prove anything against. That forces a question that was deferred while the repo was Mongo-only: the codebase now has two real deployment targets — PostgreSQL for the author's own service, MongoDB for a separate work project — so persistence must genuinely swap backends. This slice, sequenced before statechart Plan 2, makes it swap.

The thesis: **a new backend ships as a new adapter library, and the engine never learns which database it is running on.** This mirrors, one layer up, exactly what unmodified workflow-core already does — `WorkflowCore.Persistence.EntityFramework` as a base, thin `.Postgres`/`.Sqlite`/`.MongoDB` on top, each referenced only when chosen. If the engine and the statechart runtime stay provider-blind and two live adapters (Postgres and Mongo) both pass one shared contract, the seam is real. If only one adapter works, we built a single-backend coupling with extra ceremony. Two live providers is the acceptance test, the same way the policy domain is the acceptance test for statechart reusability (ADR-0015). The settled decisions are recorded as ADR-0021; this spec is the build plan that stands them up and is deleted once the work lands.

## What the spike already settled

Before committing, a throwaway spike (kept in scratchpad, not shipped) answered the one load-bearing unknown: does a workflow `JObject` `Data` round-trip through workflow-core's EF providers? Result, on both SQLite and a real PostgreSQL 16 in Docker: a nested `JObject` (objects, arrays, non-ASCII text) round-trips intact and survives a fresh-host reload, and the EF Core the 3.14.0 providers carry runs on net10 at runtime, not just restore. No custom serializer is needed on the EF side — the EF base stores `Data` as a JSON string blob. **ADR-0006's Mongo BSON serializer therefore does not port to EF; it stays Mongo-specific.** Two residuals the spike did not cover — `Event.EventData` / `ExecutionPointer.EventData` (the publish path, ADR-0006) and multi-`Children` fan-out `ControlPersistenceData` (ADR-0013) — are closed by running the existing engine suites against the EF adapter, not by new spikes.

## Target library graph

The engine and the statechart runtime reference no provider package. Each adapter references the ports it implements plus its one workflow-core provider package. A deployment references exactly one adapter.

```mermaid
flowchart TB
  subgraph core["Provider-agnostic (no database reference)"]
    ENG["Shokunin.Workflows<br/>engine — drops WorkflowCore.Persistence.MongoDB + MongoDB.Driver"]
    SC["Shokunin.Statecharts<br/>runtime — defines IEntityStore port (ADR-0018)"]
    MOD["Shokunin.Modules.Workflows<br/>module — defines ITriageDecisionStore port, no provider ref"]
  end
  subgraph ef["EF adapter family (engine-level stores + THE store resource)"]
    EFBASE["Shokunin.Persistence.EntityFramework<br/>DbContext (owns connection), EfEntityStore, workflow-core EF glue"]
    PG["Shokunin.Persistence.Postgres<br/>AddPostgresPersistence() — thin"]
  end
  subgraph mongo["Mongo adapter (engine-level stores + THE store resource)"]
    MG["Shokunin.Persistence.Mongo<br/>AddMongoPersistence() — ScopedWorkflowDataSerialization moves here"]
  end
  subgraph modpersist["Module persistence — one tiny assembly per module per provider"]
    MODPG["Shokunin.Modules.Workflows.Persistence.Postgres<br/>ITriageDecisionStore on the shared DbContext"]
    MODMG["Shokunin.Modules.Workflows.Persistence.Mongo<br/>ITriageDecisionStore on the shared Mongo handle"]
  end
  HOST["Shokunin.Host (composition root)<br/>references EXACTLY ONE provider's set"]
  PG --> EFBASE
  EFBASE -. implements .-> SC
  MG -. implements .-> SC
  EFBASE -. wires .-> ENG
  MG -. wires .-> ENG
  MODPG -->|binds to shared store| EFBASE
  MODPG -. implements .-> MOD
  MODMG -->|binds to shared store| MG
  MODMG -. implements .-> MOD
  HOST -->|build-time choice| PG
  HOST --> MODPG
  HOST -.->|or| MG
  HOST -.-> MODMG
```

## The one-store invariant and how it is enforced

Workflow-core instances, the statechart entity store and transition log, and every domain store persist to one backend — never workflow-core on Mongo with the entity store on EF, or any split (ADR-0018's torn-write hazard). Enforcement is structural, not documentary, and it rides on a single owned resource: the provider adapter's `AddPostgresPersistence` / `AddMongoPersistence` establishes exactly one store resource (the `DbContext` and connection, or the Mongo database handle) and wires the workflow host persistence and the engine-level `IEntityStore` against it. Every module store binds to that same shared resource — it never opens its own connection — so a host references one provider's set (the adapter plus that provider's module-persistence assemblies) and cannot half-configure: a module-store assembly for the wrong provider finds no matching store handle to resolve and fails fast at composition. The engine and the service expose no `UseMongoDB`-for-workflows-only registration to reach past this with. A swap is a one-line composition change plus a different referenced provider set, resolved at build time. There is deliberately no runtime provider switch — a runtime switch would require shipping every provider assembly, which is the dead-reference cost the whole design avoids.

## Extraction map — what moves where

- **`Shokunin.Workflows`**: remove the `WorkflowCore.Persistence.MongoDB`, `MongoDB.Driver`, and Snappier-pin references; move `Persistence/ScopedWorkflowDataSerialization.cs` and `Persistence/JObjectBsonSerializer.cs` into `Shokunin.Persistence.Mongo`. The engine keeps only the `WorkflowCore` core reference.
- **`Shokunin.Persistence.Mongo` (new)**: the moved BSON serializer, a `MongoEntityStore : IEntityStore` (+ transition log), the domain-store Mongo implementations that survive (see below), and `AddMongoPersistence()` wiring `UseMongoDB` + `EnsureRegistered()` + all stores.
- **`Shokunin.Persistence.EntityFramework` (new)**: an EF `DbContext`, `EfEntityStore : IEntityStore` (+ transition log) with the entity `JObject data` mapped via a `ValueConverter<JObject,string>` (or `jsonb`), and the workflow-core EF provider glue shared by relational tops.
- **`Shokunin.Persistence.Postgres` (new)**: thin — `AddPostgresPersistence()` calling `UsePostgreSQL` + the EF base wiring.
- **`Shokunin.Modules.Workflows.Persistence.Postgres` (new)** and **`Shokunin.Modules.Workflows.Persistence.Mongo` (new)**: one tiny assembly per provider holding this module's store implementations — for slice 1, `ITriageDecisionStore` — each binding to the shared store resource the adapter owns (the EF `DbContext` / the Mongo database handle), never opening its own connection, and exposing a small registration extension the composition root calls. This is the day-one split (ADR-0021): a domain store never lives in the provider adapter, so no adapter is ever reopened when a module is added.
- **Service (`Shokunin.Modules.Workflows`)**: drop its direct Mongo references; the module keeps the `ITriageDecisionStore` **port** but no provider implementation. The `WorkflowsInitializer` bring-up stops calling `ScopedWorkflowDataSerialization.EnsureRegistered()` directly (the adapter owns that). The toy store/workflow (`MongoToyRecordStore`, `ToyRecord`, `toy-workflow.json`) is walking-skeleton scaffolding and is **deleted**, not ported to two backends.
- **Docs/config**: ADR-0006 and ADR-0013 gain a note narrowing them to the Mongo adapter; CLAUDE.md's "only Mongo and in-memory are verified" is corrected to name Postgres; a `docker-compose.yml` stands up Postgres for the running stack (a UI is the next workload).

## Testing strategy

Behavior tests, observable state, per the repo's discipline. One shared `IEntityStore` (and `ITriageDecisionStore`) contract test runs against **both** adapters — the EF/Postgres one via a throwaway Docker Postgres (Testcontainers), the Mongo one via the existing EphemeralMongo — asserting identical observable behavior, and (per ADR-0021 and the swapping-providers findings) asserting that domain-owned invariants like uniqueness hold identically on both. The existing engine durability / event-wait / fan-out suites are re-run against the EF/Postgres adapter to close the two spike residuals (EventData path, `ControlPersistenceData` fan-out). The full service integration suite passes on Postgres. `dotnet test Shokunin.sln -maxcpucount:1` remains mandatory.

## Deliberate deferrals

- **SQLite adapter** — a near-free thin top on the EF base, deferred until a zero-install dev story is actually asked for; Postgres and Mongo are the two real targets.
- **Identity abstraction** — the same composition-root seam shape, built when authentication exists, not speculatively.

## Kill switches

- If the engine cannot be made to compile and pass its suite with zero `WorkflowCore.Persistence.*` / `MongoDB.Driver` references, the extraction is incomplete — find the leak, do not ship a "mostly agnostic" engine.
- If a workflow-core member beyond `Data` (EventData, `ControlPersistenceData`) does not round-trip through the EF adapter, that is the ADR-0006 wall in EF form — solve it in the adapter through the public API (a value converter / serializer registration), never a fork (ADR-0002).
- If the one-store invariant cannot be made structurally unreachable — if a caller can still wire two backends — the enforcement is documentary and has failed; close the path, do not rely on a convention.
