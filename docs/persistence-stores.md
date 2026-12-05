# Persistence Stores and the One-Store Invariant

Shokunin keeps its workflow and statechart engines provider-agnostic and places every storage backend in dedicated adapter assemblies (see [ADR-0021](adr/0021-persistence-provider-adapters-one-store.md) and [ADR-0029](adr/0029-provider-owned-schema.md)). A running Shokunin deployment selects **exactly one** persistence provider at its composition root so workflow instances, entities, transition logs, definitions, commands, and locks all live in one consistent backend.

## Supported Stores

| Store | Scope | Supported Ports | Intended Use |
|---|---|---|---|
| **PostgreSQL** | Full host + engine | WorkflowCore (`wfc` schema), `IEntityStore`, `IEntityQuery`, `IDefinitionStore`, `ICommandStore`, `IEntityLock`, WorkflowCore `IDistributedLockProvider`, `ISchemaInitializer` | Production `Shokunin.Host` deployments and embedded durable hosts |
| **MongoDB** | Full host + engine | WorkflowCore, `IEntityStore`, `IEntityQuery`, `IDefinitionStore`, `ICommandStore`, `IEntityLock`, WorkflowCore `IDistributedLockProvider`, `ISchemaInitializer` | Production `Shokunin.Host` deployments and embedded durable hosts |
| **SQLite** | Single-process `Shokunin.Host` + desktop / embedded durable engine | WorkflowCore (`WorkflowCore.Persistence.Sqlite`), `IEntityStore` (`EfEntityStore`), `IEntityQuery` (`EfEntityQuery`), `IDefinitionStore` (`SqliteDefinitionStore`), `ICommandStore` (`SqliteCommandStore`), `IEntityLock` (`SqliteEntityLock`), `ISchemaInitializer` (EF Core migrations + WAL mode) | Single-file durable desktop apps, CLI tools, and zero-container local hosts needing full relational + WorkflowCore durability |
| **FileSystem** | Single-process `Shokunin.Host` (default) + desktop / embedded engine | WorkflowCore (in-memory + `ActivityStartupRecovery`), `IEntityStore`, `IEntityQuery`, `IEntityLock` (`InProcessEntityLock`), `IDefinitionTextResolver`, `IDefinitionStore`, `ICommandStore`, `ISchemaInitializer` | Single-user desktop apps (e.g. Tauri sidecar on loopback), Git-backed statecharts/entities, and GitOps tooling |
| **In-Memory** | Engine only (test doubles) | `IEntityStore` (`InMemoryEntityStore`), `IEntityQuery` (`InMemoryEntityQuery`) | Single-threaded unit tests only; never for production |

## How the One-Store-Per-Instance Rule Is Enforced

Shokunin enforces one persistence provider per process through five structural mechanisms rather than runtime convention:

1. **Code-level selection at the composition root.** `service/src/Shokunin.Host/Program.cs` constructs a single `PersistenceSelection` (`PersistenceProvider.Postgres`, `PersistenceProvider.Mongo`, `PersistenceProvider.FileSystem`, or `PersistenceProvider.Sqlite`) and passes it to `HostComposition.ConfigureServices(builder, selection)` and `HostComposition.InitializeSchema(app, selection)`. There is deliberately no `Workflows:Provider` runtime config toggle — changing a deployment's backend is a reviewed one-line edit at the composition root.
2. **Exclusive branching in `HostComposition.ConfigurePersistence`.** `HostComposition` has one private `ConfigurePersistence` entry point that executes exactly one provider branch (`Postgres`, `Mongo`, `FileSystem`, or `Sqlite`), never more than one. Engine persistence, definitions catalog, commands, and locking all come from that single branch.
3. **No `IModule` auto-discovery for persistence.** `ModuleDiscovery` scans `Shokunin.Modules.*` assemblies for `IModule` implementations, but provider persistence assemblies (`*.Persistence.Postgres`, `*.Persistence.Mongo`, `*.Persistence.FileSystem`, `*.Persistence.Sqlite`) deliberately never implement `IModule`. Even though `Shokunin.Host` references all four providers' assemblies, only the branch explicitly invoked by `HostComposition.ConfigurePersistence` registers services.
4. **Registration-time guard on `IServiceCollection`.** Every `Add*Persistence` and `Add*Locking` extension method calls `services.EnsureSinglePersistenceProvider(...)` (from `Shokunin.Persistence.Abstractions`). The first registration records a `PersistenceProviderRegistration` marker and tracks its single-instance store/lock ports (`IEntityStore`, `IEntityQuery`, `IDefinitionStore`, `ICommandStore`, `IEntityLock`, `IDefinitionTextResolver`); calling a registration method from any other provider on the same `IServiceCollection` throws `InvalidOperationException` immediately.
5. **Build-time validation when building `IServiceProvider`.** `HostComposition.ConfigureServices` wraps `DefaultServiceProviderFactory` (with `ValidateScopes = true` and `ValidateOnBuild = true`) in `ValidatingPersistenceServiceProviderFactory(requireProvider: true)`. At `builder.Build()` time, `services.ValidatePersistenceRegistrations(...)` runs automatically and throws `InvalidOperationException` if no provider is registered, if multiple provider markers exist, if any single-instance store port was registered more than once (for example calling `AddFileSystemEntityPersistence` twice), or if a manual store registration references an implementation from a conflicting Shokunin provider assembly. Custom standalone hosts can call `services.ValidatePersistenceRegistrations(requireProvider: true)` directly or use `ValidatingPersistenceServiceProviderFactory` before `BuildServiceProvider()`. `OneStoreInvariantTests` and `PersistenceProviderValidationTests` verify these invariants automatically.

## `IServiceCollection` Registration Reference

Each provider exposes explicit `IServiceCollection` extension methods split along the engine-vs-module boundary (ADR-0021).

### PostgreSQL

| Method | Assembly | Registers |
|---|---|---|
| `AddPostgresPersistence(connectionString, pollInterval?)` | `Shokunin.Persistence.Postgres` | WorkflowCore EF/Postgres (`wfc` schema), `StatechartDbContext`, `IEntityStore` (`EfEntityStore`), `IEntityQuery` (`EfEntityQuery`), `IUniqueViolationClassifier`, `ISchemaInitializer` |
| `AddDefinitionsPostgresPersistence(connectionString)` | `Shokunin.Modules.Definitions.Persistence.Postgres` | `DefinitionsDbContext`, `IDefinitionStore` (`PgDefinitionStore`), `ISchemaInitializer` |
| `AddEntitiesPostgresPersistence(connectionString)` | `Shokunin.Modules.Entities.Persistence.Postgres` | `CommandsDbContext`, `ICommandStore` (`PgCommandStore`), `ISchemaInitializer` |
| `AddPostgresLocking(connectionString)` | `Shokunin.Locking.Postgres` | Medallion `IDistributedLockProvider`, `IEntityLock`, WorkflowCore `IDistributedLockProvider` (with dedicated non-multiplexed connections for entity locks and 5s keepalive) |

### MongoDB

| Method | Assembly | Registers |
|---|---|---|
| `AddMongoPersistence(connectionString, databaseName, pollInterval?)` | `Shokunin.Persistence.Mongo` | WorkflowCore MongoDB, shared `IMongoClient` and `IMongoDatabase` singletons, `IEntityStore` (`MongoEntityStore`), `IEntityQuery` (`MongoEntityQuery`), `ISchemaInitializer` |
| `AddDefinitionsMongoPersistence()` | `Shokunin.Modules.Definitions.Persistence.Mongo` | `IDefinitionStore` (`MongoDefinitionStore`), `ISchemaInitializer` (binds to shared `IMongoDatabase`) |
| `AddEntitiesMongoPersistence()` | `Shokunin.Modules.Entities.Persistence.Mongo` | `ICommandStore` (`MongoCommandStore`), `ISchemaInitializer` (binds to shared `IMongoDatabase`) |
| `AddMongoLocking(connectionString, databaseName)` | `Shokunin.Locking.Mongo` | Medallion `IDistributedLockProvider`, `IEntityLock`, WorkflowCore `IDistributedLockProvider` |

### FileSystem (Workflows In-Memory + Git-Backed Folders)

| Method | Assembly | Registers |
|---|---|---|
| `AddFileSystemPersistence(entitiesDirectory, definitionsDirectory?, pollInterval?)` | `Shokunin.Persistence.FileSystem` | Single-call desktop/local-app stack: WorkflowCore in-memory (`MemoryPersistenceProvider` + `SingleNodeLockProvider`), `FileSystemEntityStore` (`IEntityStore`), `FileSystemEntityQuery` (`IEntityQuery`), `InProcessEntityLock` (`IEntityLock`), `ISchemaInitializer`, and optional `FileSystemDefinitionTextResolver` (`IDefinitionTextResolver`) |
| `AddFileSystemEntityPersistence(entitiesDirectory)` | `Shokunin.Persistence.FileSystem` | `FileSystemEntityStore`, `IEntityStore`, `IEntityQuery` (`FileSystemEntityQuery`), `ISchemaInitializer` (`FileSystemDirectoryInitializer`) |
| `AddFileSystemLocking()` | `Shokunin.Persistence.FileSystem` | `InProcessEntityLock` (`IEntityLock`) for single-process mutual exclusion |
| `AddFileSystemDefinitionTextResolver(definitionsDirectory)` | `Shokunin.Persistence.FileSystem` | `IDefinitionTextResolver` (`FileSystemDefinitionTextResolver`) |
| `AddDefinitionsFileSystemPersistence(definitionsDirectory)` | `Shokunin.Modules.Definitions.Persistence.FileSystem` | `IDefinitionStore` (`FileSystemDefinitionStore`), `ISchemaInitializer` (`FileSystemDirectoryInitializer`) |
| `AddEntitiesFileSystemPersistence(commandsDirectory)` | `Shokunin.Modules.Entities.Persistence.FileSystem` | `ICommandStore` (`FileSystemCommandStore`), `ISchemaInitializer` (`FileSystemDirectoryInitializer`) |

## How to Enable Each Store

### 1. Enabling PostgreSQL in `Shokunin.Host` (Default)

`service/src/Shokunin.Host/Program.cs` already selects PostgreSQL by default:

```csharp
var selection = new PersistenceSelection(
    PersistenceProvider.Postgres,
    connectionString,
    builder.Configuration["Workflows:DatabaseName"]);

HostComposition.ConfigureServices(builder, selection);
var app = builder.Build();
await HostComposition.InitializeSchema(app, selection);
HostComposition.ConfigurePipeline(app);
app.Run();
```

Set `Workflows:ConnectionString` (or environment variable `Workflows__ConnectionString`) to a PostgreSQL connection string. `HostComposition.InitializeSchema` acquires a Postgres advisory lock (`shokunin-schema-bootstrap`) and runs every registered EF migration initializer before the workflow host starts.

### 2. Switching `Shokunin.Host` to MongoDB

Change the `PersistenceProvider` argument in `service/src/Shokunin.Host/Program.cs` from `PersistenceProvider.Postgres` to `PersistenceProvider.Mongo`:

```csharp
var selection = new PersistenceSelection(
    PersistenceProvider.Mongo,
    connectionString,
    builder.Configuration["Workflows:DatabaseName"]);
```

Configure both `Workflows:ConnectionString` (MongoDB URI) and `Workflows:DatabaseName` (required when `Provider == PersistenceProvider.Mongo`; startup throws `InvalidOperationException` if omitted). `HostComposition.InitializeSchema` runs the idempotent Mongo index initializers before starting the workflow host.

### 3. Enabling FileSystem in `Shokunin.Host` or Embedded Desktop Apps

To run `Shokunin.Host`'s HTTP endpoints (`POST /v1/entities/{id}/commands`, `GET /v1/commands/{id}`, `GET /v1/entities`, `GET /v1/entities/{id}`, and the Definitions catalog) on disk with no Postgres, Mongo, or Keycloak, select `PersistenceProvider.FileSystem` and configure loopback-only local token authorization (`Security:Mode = "Local"` and a per-launch `Security:LocalToken`):

```csharp
var selection = new PersistenceSelection(
    PersistenceProvider.FileSystem,
    ConnectionString: "./statecharts",
    DatabaseName: null);

builder.Configuration["Security:Mode"] = "Local";
builder.Configuration["Security:LocalToken"] = perLaunchToken;
builder.Configuration["urls"] = "http://127.0.0.1:5055";

HostComposition.ConfigureServices(builder, selection);
var app = builder.Build();
await HostComposition.InitializeSchema(app, selection);
HostComposition.ConfigurePipeline(app);
app.Run();
```

Local authorization mode validates `Authorization: Bearer <token>` against `Security:LocalToken` using constant-time comparison, attributes transitions to `Security:LocalActor` (default `user:local`), grants all Shokunin scopes, and refuses to start if any configured or bound address is non-loopback (rejecting `0.0.0.0`, `[::]`, `*`, `+`, `ASPNETCORE_HTTP_PORTS`/`HTTPS_PORTS`, and non-loopback hosts or Kestrel `ListenAnyIP` bindings).

For embedded in-process desktop apps or CLI tools without the HTTP host, call `AddFileSystemPersistence(...)` once on `IServiceCollection` and validate before building the provider:

```csharp
using Shokunin.Persistence.Abstractions;
using Shokunin.Persistence.FileSystem;

services.AddFileSystemPersistence(
    entitiesDirectory: "./statecharts/entities",
    definitionsDirectory: "./statecharts/definitions",
    pollInterval: TimeSpan.FromMilliseconds(100));

services.ValidatePersistenceRegistrations(requireProvider: true);
```

If you also use `DefinitionsModule` and `AddDefinitionsFileSystemPersistence("./statecharts/definitions")` to publish and deprecate definitions via `IDefinitionStore`, leave `definitionsDirectory` `null` on `AddFileSystemPersistence` because `DefinitionsModule` registers its own `IDefinitionTextResolver` over `IDefinitionStore` (`HostComposition` handles this automatically).

**Durability boundary and crash recovery:** Entities, transition logs, command receipts, and published definitions persist across restarts as pretty-printed camelCase JSON files on disk. WorkflowCore's execution state runs in memory via WorkflowCore's built-in `MemoryPersistenceProvider`, and `InProcessEntityLock` enforces single-process mutual exclusion — do not run multiple replicas against the same folder. On startup, `ActivityStartupRecovery`, `DeadlineStartupRecovery`, `DeferredCommandDrainer`, and `ParentNotificationCoordinator.ReconcileParentsAsync` recover orphaned activities, elapsed deadlines, deferred commands, and missed parent rollup notifications automatically. `FileSystemEntityStore` also maintains an in-memory parent/children index built once lazily from disk and updated synchronously on `Create`/`Save`/`SaveWithLog` so child rollups (`SummarizeChildren`) and parent-scoped listings avoid full directory scans (call `RefreshIndex()` if external tools mutate entity files while running).

On disk, the folders use pretty-printed camelCase JSON for clean Git diffs:

```text
statecharts/
  commands/
    cmd-1.json                                     # command receipt, fingerprint, claim & terminal status
  definitions/
    order/
      v1.json                                      # exact verbatim definition bytes
      v1.meta.json                                 # kind, contentHash, status, createdUtc, createdBy
  entities/
    550e8400-e29b-41d4-a716-446655440000.json      # entity snapshot + transition log (atomic SaveWithLog)
```

Naming `EntityInstance.Id` with `PseudoKey.New().ToString()` produces `<pseudoKey>.json` filenames automatically. Every store validates IDs through `FileSystemPathGuard` to reject path traversal and invalid filename characters.

### 4. Using In-Memory Doubles in Tests

Construct `InMemoryEntityStore` and `InMemoryEntityQuery` directly inside unit tests — they intentionally have no `IServiceCollection` extension so they cannot be wired into a production host by accident:

```csharp
var store = new InMemoryEntityStore();
var query = new InMemoryEntityQuery(store);
```

## Contract Test Verification

Every production-capable adapter is held to the same shared contract test suites:

- `EntityStoreContractTests` — run by `PostgresEntityStoreTests`, `MongoEntityStoreTests`, `FileSystemEntityStoreTests`, and `SqliteEntityStoreTests`.
- `EntityQueryContractTests` — run by `PostgresEntityQueryTests`, `MongoEntityQueryTests`, `FileSystemEntityQueryTests`, and `SqliteEntityQueryTests`.
- `DefinitionStoreContractTests` — run by `PostgresDefinitionStoreTests`, `MongoDefinitionStoreTests`, `FileSystemDefinitionStoreTests`, and `SqliteDefinitionStoreTests`.
- `CommandStoreContractTests` — run by `PostgresCommandStoreTests`, `MongoCommandStoreTests`, `FileSystemCommandStoreTests`, and `SqliteCommandStoreTests` in `Shokunin.IntegrationTests`.
- `CommandIntakeTests` and `StatechartWalkTests` — run against Postgres, Mongo, and FileSystem hosts, plus `SqliteHostTests` and `SqliteWorkflowDurableTests` for end-to-end SQLite restart durability.
o `IServiceCollection` extension so they cannot be wired into a production host by accident:

```csharp
var store = new InMemoryEntityStore();
var query = new InMemoryEntityQuery(store);
```

## Contract Test Verification

Every production-capable adapter is held to the same shared contract test suites:

- `EntityStoreContractTests` — run by `PostgresEntityStoreTests`, `MongoEntityStoreTests`, and `FileSystemEntityStoreTests`.
- `EntityQueryContractTests` — run by `PostgresEntityQueryTests`, `MongoEntityQueryTests`, and `FileSystemEntityQueryTests`.
- `DefinitionStoreContractTests` — run by `PostgresDefinitionStoreTests`, `MongoDefinitionStoreTests`, and `FileSystemDefinitionStoreTests`.
- `CommandStoreContractTests` — run by `PostgresCommandStoreTests`, `MongoCommandStoreTests`, and `FileSystemCommandStoreTests` in `Shokunin.IntegrationTests`.
- `CommandIntakeTests` and `StatechartWalkTests` — run against Postgres, Mongo, and FileSystem hosts in `Shokunin.IntegrationTests`.
