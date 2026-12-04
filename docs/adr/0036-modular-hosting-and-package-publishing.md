# 36. Modular hosting, pluggable authentication, and full-solution package publishing

Status: accepted

## Context

`Shokunin.Workflows` was previously the only packable NuGet package in the repository. Every other engine library, service module, persistence adapter, and composition root lived inside the solution for `Shokunin.Host` alone. An external application — whether a standalone web service, an existing ASP.NET Core web application embedding Shokunin alongside its own routes and authentication, a desktop loopback HTTP sidecar (such as Tauri or Electron), or a headless in-process desktop/CLI application — could not install Shokunin as packages, pick its persistence provider and authentication provider, register custom workflow steps, and run a Shokunin host.

Three structural couplings stood in the way. First, `Shokunin.Host` was an executable (`Microsoft.NET.Sdk.Web`) that referenced all three persistence providers (`Postgres`, `Mongo`, `FileSystem`), all module persistence adapters, both locking libraries, and `Microsoft.AspNetCore.Authentication.JwtBearer`, and directly instantiated `PostgresDistributedSynchronizationProvider` inside `HostComposition.InitializeSchema`. Second, authentication and authorization lived as `internal` types inside `Shokunin.Host/Security/`, switched on a string config key (`Security:Mode`), with `ScopeHandler` duplicating Keycloak's `"scope"` claim parsing instead of evaluating `ICurrentUser.Scopes`. Third, `Shokunin.Modules.{Definitions,Entities,Workflows}` each carried `<FrameworkReference Include="Microsoft.AspNetCore.App" />` and `FastEndpoints` exclusively for their `Transport/` folders, `ModuleDiscovery` relied on `DependencyContext.Default!` (which fails under `PublishSingleFile=true`), `WorkflowsModule` hardcoded an empty `IStepTypeRegistry`, and ADR-0032's runtime-lifecycle split left `WorkflowsInitializer` inside the Workflows module while statechart services were registered at the composition root.

## Decisions

### Split module HTTP endpoints into sibling `*.Http` assemblies (Option B)

The `Transport/` folders of `Shokunin.Modules.Definitions`, `Shokunin.Modules.Entities`, and `Shokunin.Modules.Workflows` move into `Shokunin.Modules.Definitions.Http`, `Shokunin.Modules.Entities.Http`, and `Shokunin.Modules.Workflows.Http`, keeping their exact `Shokunin.Modules.<Module>.Transport` namespaces so OpenAPI operation IDs and the generated TypeScript client remain byte-identical. The three domain modules drop `Microsoft.AspNetCore.App`, `FastEndpoints`, and `Shokunin.Web` completely, enabling a zero-ASP.NET-Core headless host (`Shokunin.Hosting`) for in-process desktop, CLI, and worker applications. Because `ModuleIdentity` identifies a module by the first segment after `Shokunin.Modules.`, all compile-time rules (`SK0001`–`SK0009`) continue to govern every endpoint and layer boundary unchanged.

### Introduce layered reusable hosting, persistence bundle, and auth packages

Composition moves out of the `Shokunin.Host` executable into focused, packable libraries:

- **`Shokunin.Hosting`** owns the headless composition root (`IShokuninBuilder`, `AddShokunin`, `InitializeShokuninSchemaAsync`, `UseInProcessUser`), explicit registration of the built-in modules (no `DependencyContext.Default` scanning), fluent step registration (`AddStep<TStep>(logicalName)` populating both DI and `IStepTypeRegistry`), and the unified `ShokuninRuntimeHostedService` that owns both WorkflowCore host startup and the statechart runtime lifecycle (closing ADR-0032's split-lifecycle open edge).
- **`Shokunin.Hosting.AspNetCore`** layers FastEndpoints, unified scope authorization (`ScopeHandler` evaluating `ICurrentUser.IsAuthenticated && ICurrentUser.Scopes.Contains(...)`), explicit endpoint assembly wiring (`ShokuninWebHost.DefaultEndpointAssemblies`), optional OpenAPI/Scalar and liveness mapping, and two pipeline modes: dedicated (`UseShokuninHost`) and embedded inside an existing ASP.NET Core application (`MapShokuninEndpoints` + `ShokuninWebOptions.ConfigureForEmbeddedApp()`).
- **`Shokunin.Hosting.Persistence.{Postgres,Mongo,FileSystem}`** provide one-stop persistence bundles so a consumer installs only the single backend it selects, restoring ADR-0021's dependency-graph isolation in addition to build-time DI validation (`ValidatingShokuninServiceProviderFactory`). Postgres advisory-locked schema bootstrapping moves behind a provider-owned `ISchemaBootstrapCoordinator` port in `Shokunin.Persistence.Abstractions`, removing all Postgres references from `Shokunin.Hosting`.
- **`Shokunin.Auth.Jwt`** and **`Shokunin.Auth.LocalToken`** extract HTTP authentication into minimal-dependency packages (`Shokunin.Auth.LocalToken` has zero `JwtBearer` dependency and registers its loopback URL validator via `IShokuninPipelineValidator`). `Shokunin.Auth.Jwt` preserves Keycloak defaults while exposing `ResolveActor`, `ResolveScopes`, and `ConfigureJwtBearer` delegates for other OIDC issuers. Existing ASP.NET Core web apps can call `UseCustomAuth<TCurrentUser>()` to plug in their own authentication scheme while keeping Shokunin's scope enforcement intact.
- **`Shokunin.Host`** remains in the repository as a thin non-packable reference executable consuming the same packages, continuously dogfooding the public hosting surface through `Shokunin.IntegrationTests` and `bun run codegen`.

### Fail-fast authentication validation across headless and HTTP hosts

`ValidatingShokuninServiceProviderFactory` (and `ValidateShokuninRegistrations`) enforce both ADR-0021's single-persistence-provider invariant and Slice 5A's default-deny invariant at `Build()` time. Building a host with zero or multiple auth providers throws `InvalidOperationException`, and `UseInProcessUser` is explicitly rejected on `Shokunin.Hosting.AspNetCore` so an in-process identity can never expose an unauthenticated HTTP API.

### Automatic catalog-driven workflow registration

`DefinitionPublisher` accepts an optional `IWorkflowDefinitionRegistrar` implemented by `Shokunin.Hosting` (`CatalogWorkflowRegistrar`) over `IWorkflowRegistry`. Publishing a `DefinitionKind.Workflow` definition validates and stores it, then immediately registers (or replaces) the loaded `WorkflowDefinition` in WorkflowCore. On host startup, `ShokuninRuntimeHostedService` pages through all active `DefinitionKind.Workflow` entries in `IDefinitionStore` and registers them before `IWorkflowHost.Start()` and `ActivityStartupRecovery`, so catalog-published workflows survive restarts and execute as statechart activities automatically.

### Lockstep private package publishing (.NET NuGet + TypeScript npm)

Root `Directory.Build.props` centralizes shared NuGet metadata (`IsPackable=false` default, `RepositoryUrl` pointing to this private repository, embedded PDBs, XML docs, `PrivateAssets="all"` on analyzer references), and every library project under `engine/src/` and `service/src/` opts in with `<IsPackable>true</IsPackable>`. All NuGet packages publish in lockstep SemVer to the private GitHub Packages NuGet feed. `clients/typescript/` upgrades `shokuninFetcher.ts` to support configurable `baseUrl`, bearer-token injection (`getAccessToken`), and `globalThis.fetch`, adds `createShokuninClient(...)` in `index.ts`, and publishes as `@satish-krishna/shokunin-client` to GitHub Packages npm under the same release tag.

## Consequences

External web services, existing ASP.NET Core applications, Tauri/Electron loopback desktop sidecars, and pure in-process .NET desktop/CLI applications can all host Shokunin by installing 2–3 packages and writing ~15 lines of startup code, pulling in only the persistence driver and authentication stack they chose.

One external dependency constraint remains documented for consumers: `Shokunin.Hosting.Persistence.Postgres` pins Entity Framework Core 9 (`9.0.22`) to match unmodified `WorkflowCore.Persistence.PostgreSQL 3.22.0` (ADR-0002). A `.NET 10` web application embedding Shokunin in-process alongside its own EF Core 10 `DbContext` will hit a package version conflict until WorkflowCore ships EF Core 10 support; MongoDB and FileSystem bundles carry no EF Core dependency and are unaffected.
