# Shokunin.Workflows — v1 Loader Notes

Shokunin.Workflows is a schema-driven orchestration engine library built on **unmodified workflow-core 3.14.0** (no fork — every customization goes through public extension points). It replaces `WorkflowCore.DSL` with a custom JSON-to-`WorkflowDefinition` loader in which the workflow data is a Newtonsoft `JObject` and every step binds typed DTOs over it through declared JSON schemas and path expressions.

The load-bearing decisions are recorded as ADRs in `docs/adr/` (0000-0021); the format is specified in `docs/format.md`.

## What v1 proves (all on unmodified workflow-core, no fork)

- **JObject-as-Data** persisted through the stock Mongo provider via a serializer **scoped to `WorkflowInstance.Data` only** — no process-wide blast radius (ADR-0003, ADR-0006).
- **Custom JSON loader** — no DSL, no dynamic-LINQ, no quoted-string inputs — building `WorkflowDefinition` programmatically with constant-expression `Inputs` (ADR-0004; Task 6).
- **Routing** — leaf (linear `next`) and branching (`outcomes` / `outcomeFrom` / `default`) via workflow-core's native `Outcomes`: `ValueOutcome` per key plus an `ExpressionOutcome` fallback for `default` (ADR-0007; Tasks 6-7).
- **Path binding** — JSONPath / JMESPath through a DI binder registry, workflow-level `inputLanguage` (default jsonpath), **no LINQ binder**; the JMESPath binder is stateless (ADR-0005; Task 4).
- **Step-owned schemas** — input/output JSON schemas derived from each step's `TInput`/`TOutput` DTOs via NJsonSchema (MIT), enabling enum-based branch-exhaustiveness (Task 9a).
- **Validation and safety** — load-time structural checks (including an unknown `inputLanguage` failing fast at `Load()`, spec §4.1) + enum-exhaustiveness + numeric-enum rejection, and a runtime unmatched-outcome **fail-fast** (a synthetic guard step terminates the instance rather than letting it silently stall) — spec §6/§7 (Task 9b, hardened in the final pre-merge review).
- **Error handling** — native `onError` (retry / suspend / terminate / compensate) plus engine-enforced `maxRetries` (native retry is uncapped) via a host-attached `OnStepError` enforcer (ADR-0008, ADR-0009; Task 8).
- **CVE-2024-51417** neutralized by an explicit `System.Linq.Dynamic.Core` 1.6.0 override; the coexisting DSL confirmed to run under it (ADR-0004; Task 1).

## Dev-running the deployable host

The deployable composition root, `service/src/Shokunin.Host`, selects Postgres explicitly (ADR-0021) and reads `Workflows:ConnectionString` eagerly at startup. For a local dev loop: `docker compose up -d` (repo-root `docker-compose.yml`) starts a `postgres:16-alpine` container that `service/src/Shokunin.Host/appsettings.Development.json` is already wired to, then `dotnet run --project service/src/Shokunin.Host`. See the root `README.md`'s "Running the deployable service (dev)" section for the full sequence. This does not affect the test suite: the integration tests' `SkeletonAppFactory` sets `Workflows__ConnectionString` via environment variables pointing at its own ephemeral Testcontainers Postgres, which overrides `appsettings.Development.json`.

## Host integration — what a consuming host MUST register and wire

The library ships mechanisms; the host owns hosting (ADR-0001). A consuming host must:

- Register DI singletons: `IStepTypeRegistry` (logical name to step `Type`), `IBinderRegistry` (jsonpath / jmespath), `IStepSchemaProvider`, and `IStepErrorPolicyStore`.
- **Register your step types in DI — this is the primary construction model.** A `SchemaStep` subclass is built by workflow-core's `ConstructBody`, which resolves `GetService(BodyType)` first and falls back to a public parameterless constructor only when that returns null. Register each concrete step (`services.AddTransient<MyStep>()`) so it can constructor-inject its own dependencies — an HTTP client, a repository, a domain service — because reaching the systems it orchestrates is what a real step does. A pure, dependency-free step may skip registration and ride the parameterless fallback, but DI is the intended path; reflection is the convenience for the trivial case. Either way `SchemaStep` itself carries no framework dependency: the loader resolves `inputLanguage` against `IBinderRegistry` once at `Load()` and injects the resulting `IPathBinder` into each step's `Binder` property as a constant Input (the same mechanism `inputPath`/`outputPath` use), so a step never re-resolves a binder at runtime.
- **`Load()` validates step constructibility, fail-fast.** Each JSON-declared step type must be EITHER DI-registered OR have a public parameterless constructor — otherwise `Load()` throws immediately, naming the step's logical id and the resolved type. This closes the "silently never constructs" footgun above at its root: previously, a step type with a constructor dependency that the consumer forgot to register in DI would make `ConstructBody`'s `GetService` return null, the parameterless `Activator` fallback throw, and the workflow instance silently stall at `WorkflowStatus.Runnable` forever with no error and no page. Backing this, `ShokuninDefinitionLoader`'s constructor takes a required `Microsoft.Extensions.DependencyInjection.IServiceProviderIsService`, which MS DI's own `ServiceProvider` supplies automatically — a DI-resolved loader needs no extra host registration for it.
- Register `ShokuninDefinitionLoader` itself as a DI singleton (`services.AddSingleton<ShokuninDefinitionLoader>();`) and **resolve it from the same container** (`provider.GetRequiredService<ShokuninDefinitionLoader>()`) rather than constructing it by hand with `new`. Its constructor takes `(IStepTypeRegistry, IStepErrorPolicyStore, IStepSchemaProvider, IBinderRegistry, IServiceProviderIsService)` — the binder registry lets `Load()` fail fast on an unknown `inputLanguage` instead of only discovering it at the first step's first execution (where native workflow-core's default `ErrorBehavior` is uncapped `Retry`), and the `IServiceProviderIsService` backs the step-constructibility check above. Resolving the loader from DI, rather than passing it a separately-constructed `IStepErrorPolicyStore`, is what makes the loader's `maxRetries` writes and the enforcer's reads land on the **same store instance by construction** — the alternative, passing the same instance by hand, is a doc-only mitigation for a silent safety-mechanism failure and ships no structural guard.
- **A host that dispatches statechart events registers the per-entity lock explicitly (ADR-0023).** Call `Shokunin.Statecharts.Redis`'s `services.AddRedisEntityLock(connectionString)` at the composition root — never auto-discovered, matching every other adapter registration in this repo. This registers a singleton `StackExchange.Redis.IConnectionMultiplexer` (shared, since StackExchange.Redis is built for that) and the `IEntityLock` singleton (`RedisEntityLock`) over it. `StatechartDispatcher`'s constructor no longer takes an `IWorkflowHost` — it is `(IServiceScopeFactory, StatechartDefinition, Func<DateTimeOffset>, ISyncWorkflowRunner, IEntityLock)`, so a host wiring the dispatcher must have both `ISyncWorkflowRunner` (see below) and `IEntityLock` resolvable before registering `IStatechartDispatcher, StatechartDispatcher`. A test that only needs in-process mutual exclusion (no real Redis container) can register `IEntityLock` against an in-memory test double instead — see `engine/tests/Shokunin.Statecharts.Durable.Tests/InMemoryEntityLock.cs` for the shape — but a real host dispatching real traffic needs the real Redis-backed lock, since the lock is what turns a concurrent write race from "correct but the loser's event is dropped" into "correct and the loser waits its turn" (ADR-0022, ADR-0023).
- **`ISyncWorkflowRunner` needs no extra registration — it comes for free from `AddWorkflow`.** `StatechartDispatcher.Dispatch` resolves it via constructor injection to run a transition synchronously (`RunWorkflowSync(TransitionWorkflow.Id, 1, input, reference: null, timeOut: TimeSpan.FromSeconds(30), persistSate: true)`) under the per-entity lock; `Shokunin.Persistence.Postgres`'s `AddPostgresPersistence` already calls `services.AddWorkflow(...)` internally, which is workflow-core's own registration for this interface, so no host-level wiring task was needed for it (unlike `IEntityLock`, which is genuinely new and does need an explicit call).
- **A Postgres store registers `IUniqueViolationClassifier` automatically.** `AddPostgresPersistence` registers `services.AddSingleton<IUniqueViolationClassifier, NpgsqlUniqueViolationClassifier>()` itself — a host does not call anything extra for this. The classifier lets `EfEntityStore.Create` map a genuinely concurrent duplicate-id insert to `ConcurrencyException` (SQLSTATE 23505) instead of a raw `DbUpdateException`, keeping `Shokunin.Persistence.EntityFramework` itself free of any Npgsql reference (ADR-0021). A different EF-based provider adapter must supply its own `IUniqueViolationClassifier` implementation the same way; the EF base has no default.
- **Persistence lives in per-provider adapter libraries, chosen explicitly at the host's composition root — never auto-discovered (ADR-0021).** A host picks exactly ONE provider and calls its whole-stack registration: Postgres via `Shokunin.Persistence.Postgres`'s `AddPostgresPersistence(connectionString, pollInterval)` plus, for a module with its own store, that module's provider-specific persistence assembly (e.g. `Shokunin.Modules.Workflows.Persistence.Postgres`'s `AddTriagePostgresPersistence()`); Mongo via `Shokunin.Persistence.Mongo`'s `AddMongoPersistence(connectionString, databaseName)` plus `Shokunin.Modules.Workflows.Persistence.Mongo`'s `AddTriageMongoPersistence()`. **One store for all data** — workflow-core's own persistence, the statechart entity store, and every module's domain store land on the same physical backend; a module's persistence assembly binds to the shared store handle the chosen adapter already owns (the `DbContext`/connection or Mongo database) rather than opening its own, so mixing providers fails to resolve at DI time instead of silently working. `service/src/Shokunin.Host/Program.cs` is the reference example: it calls `AddPostgresPersistence` + `AddTriagePostgresPersistence` directly, with no auto-discovered provider `IModule`, which is what lets `OneStoreInvariantTests` prove the running host resolves both `IEntityStore` and `ITriageDecisionStore` to the Postgres implementations structurally, not by convention. Mongo, Postgres (EF), and in-memory are all verified backends (each has its own contract-test suite against a real backend, except in-memory which is proven by `InMemoryPersistenceTests`/`InMemoryEntityStoreTests` holding `Data` by reference with no serialization at all). Only the Mongo adapter needs a custom serializer step: call `ScopedWorkflowDataSerialization.EnsureRegistered()` before the first persist when wiring Mongo (MongoDB.Bson machinery — do NOT call it on a non-Mongo host, its WALL guards will throw); the EF/Postgres adapter needs no equivalent call, since EF stores the same members as JSON blobs that Json.NET round-trips natively (ADR-0006/0013's 2026-08-20 notes).
- For `maxRetries` enforcement: register `StepErrorPolicyEnforcer` as a DI singleton too (`services.AddSingleton<StepErrorPolicyEnforcer>();` — its own dependencies, `IEnumerable<IWorkflowErrorHandler>`/`IWorkflowRegistry`/`IExecutionPointerFactory`, all come from `AddWorkflow`), then attach it: `host.OnStepError += stepErrorPolicyEnforcer.Handle;` — the library ships no `AddShokuninWorkflow`/`UseShokuninErrorHandling` wrapper by design.
- Add `System.Linq.Dynamic.Core` 1.6.0 as an explicit `PackageReference` in the consuming project (the CVE override).

### foreach

The loader's third step shape, alongside leaf (`next`) and branch (`outcomes`/`outcomeFrom`/`default`). A `foreach` container declares `foreach` (the collection expression), `do` (the loop body), and optionally `runParallel`/`next`:

```json
{
  "id": "notifyEachOrder",
  "stepType": "foreach",
  "foreach": "$.orders",
  "runParallel": false,
  "do": [
    { "id": "sendEmail", "stepType": "SendEmailStep", "inputPath": "$.customer", "next": "logIt" },
    { "id": "logIt", "stepType": "LogStep" }
  ],
  "next": "summarize"
}
```

- `stepType` on a `foreach` container must be the literal `"foreach"` (case-insensitive) — a marker the loader recognizes, never resolved via `IStepTypeRegistry` to a step class.
- `foreach` is the collection expression, evaluated by the workflow's `inputLanguage` binder against the parent document (the same `IPathBinder` every other read expression uses). Required; empty/absent fails fast at `Load()`.
- `runParallel` is optional, default `false` (sequential). `true` fans out via workflow-core's own `Foreach` primitive.
- `do` is an ordered, non-empty list of body step definitions, built into a stock `WorkflowStep<Foreach>`'s `Children` chain — `Children[0]` is the first body step's id; body-internal `next` chains the rest, exactly like top-level leaf routing.
- `next` is the optional post-loop continuation, wired as the same null-matching `ValueOutcome` leaf shape used elsewhere.

Inside `do`, a body step's `inputPath` binds against **the current item, not the document root** — `$` means the item. This is because the loader sets `BindsFromItem = true` on every body step, so `ReadInput` sources from `ctx.Item` instead of `ctx.Workflow.Data`. Items must be JSON objects for typed binding — a non-object item throws at runtime naming the actual type.

Bodies are **leaf-only and side-effect-only in v1**: no `outputPath` (the loader sets `OutputMode = Discarded`, so a body step's output is never written back into the shared document — the race that would otherwise appear under `runParallel: true`, since every iteration shares one `Data` JObject and only `ctx.Item` is per-iteration-isolated), and no `outcomes`/`outcomeFrom` (no branching inside a loop body) or nested `foreach`.

## DSL removal

`WorkflowCore.DSL` has been removed from the solution entirely — no package reference, no coexisting bridge, and the 1.6.0 `System.Linq.Dynamic.Core` override it required is gone too. The custom loader now covers leaf routing, branching, error handling, `foreach`, `if`, `while`, `parallel`, and the timer primitives (`delay`/`recur`/`schedule`) — see above and `ROADMAP.md` for what shipped and when.

## Committed follow-ons (not in v1)

- ~~**Remaining control structures** (`if` / `while` / `parallel`)~~ — done: reimplemented on the JSONPath/JMESPath binding model, and `WorkflowCore.DSL` is now deleted from the solution (one expression model, no dynamic-LINQ binder to drag back in). See `ROADMAP.md`.
- **Saga / compensation blocks** (multi-step) — v1 supports a single `compensateWith` step only.
- **Full path-vs-schema compatibility** — v1 validates `outputPath` syntax only and does not validate `inputPath` at all (no tractable path-into-schema API yet); the check is partial and documented as such.
- **Numeric-enum routing** — v1 requires string-serialized routing enums (`StringEnumConverter`) and rejects numeric-serialized routing enums at load; reconciling numeric enums is deferred.

## Known issues (pre-merge)

Resolved in the final pre-merge review's fix pass (see the task-9b report's "Final-review fixes" section for full detail):

- ~~EphemeralMongo test-concurrency flake~~ — fixed: `Shokunin.Workflows.Tests` ships an `xunit.runner.json` (`parallelizeAssembly`/`parallelizeTestCollections`: `false`) so its Mongo-backed test classes run one `mongod` at a time instead of contending under xunit's default cross-collection parallelism. Verified with several consecutive clean `dotnet test Shokunin.sln -maxcpucount:1` runs.
- ~~Policy-store instance-identity footgun~~ — fixed structurally: `ShokuninDefinitionLoader` is now DI-resolved (see "Host integration" above) rather than hand-constructed with a separately-constructed `IStepErrorPolicyStore`, so the loader's writes and the enforcer's reads share one instance by construction, not by a caller remembering to pass "the same one."
- ~~Triplicated simple-location-path parser~~ — fixed: `SchemaStep`, `StepSchema`, and `ShokuninDefinitionLoader` now all call one shared `Shokunin.Workflows.Paths.SimpleLocationPathGrammar.TryParse` for the accept/reject grammar decision (each site keeps its own diagnostic wording — see that type's remarks for why unifying the wording itself would be wrong, not just unnecessary).

Still open (see "Committed follow-ons" above):

- **Partial path-vs-schema compatibility** — `outputPath` is validated syntax-only; `inputPath` is not validated at all. No tractable path-into-schema API exists yet (see `ShokuninDefinitionLoader.ValidateOutputPathSyntax`'s remarks for the full accounting of why). Correctly scoped and documented as partial for v1.

## Test-authoring footgun: `IWorkflowHost.Stop()` deadlocks on a genuinely in-flight step

Found during the statechart-durability plan's Task 8 crash-recovery test (`TransitionCrashRecoveryTests`, 2026-08-20/21). `IWorkflowHost.Stop()` (and, transitively, disposing its `ServiceProvider`) **blocks forever** when a step's `Task` is genuinely still in flight and never completes — e.g. an activity launcher whose `Launch()` call is deliberately parked on a gate that never releases, to pin a crash point mid-step for a recovery test. The executor's worker thread is parked awaiting that never-completing `Task` and can never reach the point where it would notice a stop signal, so `Stop()` hangs the test process rather than returning.

This is not a bug to route around with a timeout or a different stop API — it is the faithful shape of what a crash-simulation test is modeling: a real process crash does not wait for a graceful shutdown either. **The fix is to simply abandon the host** — no `Stop()`, no `Dispose()`, no `using` — once the test has pinned its crash point (e.g. awaited a signal proving the step it wants stuck has actually started). Leaving the abandoned host's background poll loop running for the rest of the test process is harmless as long as the crash-forcing test double touches no shared store/host state (only an in-memory gate) and the test uses its own isolated database, so the abandoned host cannot race any other test. See `TransitionCrashRecoveryTests`' own remarks for the fully worked example (`BlockingActivityLauncher` + the "DELIBERATELY NOT wrapped in `using`" comment).

**Future crash-simulation tests: abandon the host at the pinned crash point, never call `Stop()`/`Dispose()` on a host you have deliberately left with an in-flight, never-completing step.**
