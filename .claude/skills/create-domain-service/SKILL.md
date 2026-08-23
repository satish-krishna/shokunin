---
name: create-domain-service
description: Use when adding a domain-shaped persistence port to a module in the Shokunin service. Documents where the port lives, where its per-provider implementations live, and how they are registered and proven — one shared contract test run against every provider.
---

# Create a domain-shaped store

Read `docs/adr/0021-persistence-provider-adapters-one-store.md` first, and read `service/src/Shokunin.Modules.Workflows/Domain/ITriageDecisionStore.cs` as the worked example — it is two methods, both shaped by what the module actually does with the data.

## Steps

1. Define the port in the module's `Domain/` folder as an interface named for what the module does — `ITriageDecisionStore`, never a generic `IRepository<T>`. Give it only the methods the module needs.
2. Thread a `CancellationToken` through every method and every async call inside an implementation. There is no method on a store port that does not take one.
3. Model every expected failure as a `Result<T>` carrying a modeled `Error`, never an exception. A duplicate becomes `Error.Conflict`, produced by translating the store's native uniqueness violation through an `IUniqueViolationClassifier` (`engine/src/Shokunin.Persistence.EntityFramework/IUniqueViolationClassifier.cs`, with a Postgres implementation in `engine/src/Shokunin.Persistence.Postgres/NpgsqlUniqueViolationClassifier.cs`) — never a check-then-act pre-check, which races.
4. Do not put an implementation in the module itself. Each provider gets its own small adapter assembly: `Shokunin.Modules.<Module>.Persistence.Postgres`, `Shokunin.Modules.<Module>.Persistence.Mongo`. A module referencing every provider's implementation directly is a junk drawer whose dependencies point at the whole system — ADR-0021 calls this out explicitly as the reason the split happens from a module's first day, not after it hurts.
5. A provider adapter assembly binds to the **shared store handle** the engine's persistence adapter already owns (the `DbContext` or the Mongo database handle) — it never opens its own connection. This is what keeps "one store for all data" true: workflow-core's instances, the statechart entity store, and every module's domain data land in the same physical backend.
6. Register the port's implementation **explicitly at the composition root**, in `service/src/Shokunin.Host/Program.cs` — for example `builder.Services.AddTriagePostgresPersistence()` — never through an auto-discovered `IModule`. `Shokunin.Host.csproj` carries a long remark on why: `ModuleDiscovery` enumerates every `Shokunin.Modules.*` assembly in the process, and the integration test project references both providers' persistence assemblies at once (it needs both for the shared contract test below); an auto-discovered provider module would register both providers into one host and break the one-store invariant the moment such a process ran.
7. Prove every provider against **one shared contract test**, not one test per provider. `service/tests/Shokunin.IntegrationTests/TriageDecisionStoreContractTests.cs` is the worked example: it is an abstract suite exercising `ITriageDecisionStore`'s behavior, and `PostgresTriageDecisionStoreTests`/`MongoTriageDecisionStoreTests` each subclass it against their own real backend. A swap you have not run this way is a swap you are guessing about.

## What this is not

This is not `IRepository<T>`, and it is not an EF `DbSet` exposed through an interface. The port is shaped by what the module does with its data — `Save` and `All`, in the triage-decision case — not by what a generic data-access layer can technically support. A port that could answer any LINQ query is a port that leaks the store's shape back into the domain.

## Finally

Run `dotnet test Shokunin.sln -maxcpucount:1`.
