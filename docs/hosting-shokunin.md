# Hosting Shokunin in External Web and Desktop Apps

Shokunin publishes every engine library, service module, hosting composition package, persistence bundle, and authentication provider to this repository's private GitHub Packages NuGet feed (`https://nuget.pkg.github.com/satish-krishna/index.json`), alongside the typed TypeScript client `@satish-krishna/shokunin-client` on GitHub Packages npm (`https://npm.pkg.github.com`).

## Package selection matrix

Install **one host package**, **one persistence bundle**, and **one authentication provider** matching your application shape:

| App shape | Host package | Persistence bundle (pick one) | Auth package / mode |
|---|---|---|---|
| Standalone web service | `Shokunin.Hosting.AspNetCore` | `Shokunin.Hosting.Persistence.Postgres` or `.Mongo` | `Shokunin.Auth.Jwt` |
| Existing ASP.NET Core web app | `Shokunin.Hosting.AspNetCore` | `Shokunin.Hosting.Persistence.Postgres`, `.Mongo`, or `.FileSystem` | `UseCustomAuth<TCurrentUser>()` or `Shokunin.Auth.Jwt` |
| Desktop HTTP sidecar (Tauri / Electron) | `Shokunin.Hosting.AspNetCore` | `Shokunin.Hosting.Persistence.FileSystem` | `Shokunin.Auth.LocalToken` |
| Headless in-process desktop / CLI / worker | `Shokunin.Hosting` | `Shokunin.Hosting.Persistence.FileSystem` (or `.Postgres` / `.Mongo`) | `UseInProcessUser(...)` |

Optional step packages such as `Shokunin.Workflows.Http` (`HttpCallStep`) or your own `SchemaStep<TInput, TOutput>` libraries are registered via `.AddStep<TStep>("logical-name")`.

## 1. Standalone Web Service (PostgreSQL + JWT/OIDC + Custom Steps)

```csharp
using Shokunin.Auth.Jwt;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.Postgres;

var builder = WebApplication.CreateBuilder(args);

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UsePostgresPersistence(builder.Configuration["Workflows:ConnectionString"]!)
        .UseJwtAuth(builder.Configuration.GetSection("Security"))
        .AddStep<FraudCheckStep>("fraud-check");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();
app.UseShokuninHost();
app.Run();
```

For non-Keycloak OIDC issuers (Entra ID, Auth0, Cognito), customize `ResolveActor`, `ResolveScopes`, or `ConfigureJwtBearer` inside `UseJwtAuth(options => ...)`.

## 2. Embedding Inside an Existing ASP.NET Core Web App

When mounting Shokunin inside a web app that already owns its authentication scheme, fallback policy, exception handler, and routes, call `ConfigureForEmbeddedApp(...)`, plug in your app's `ICurrentUser` via `UseCustomAuth<TCurrentUser>()`, and call `app.MapShokuninEndpoints()` after your app's `UseAuthentication()` / `UseAuthorization()`:

```csharp
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.Mongo;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication(...);
builder.Services.AddControllers();

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UseMongoPersistence(connStr, "myapp_shokunin")
        .UseCustomAuth<MyAppCurrentUser>()
        .ConfigureWeb(web => web.ConfigureForEmbeddedApp(routePrefix: "shokunin"))
        .AddStep<ApproveOrderStep>("approve-order");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapShokuninEndpoints();
app.Run();
```

If your parent app already calls `AddFastEndpoints(...)` and `UseFastEndpoints(...)`, set `web.ConfigureFastEndpoints = false` and include `ShokuninWebHost.DefaultEndpointAssemblies` in your own `AddFastEndpoints` assemblies list.

Note on EF Core versions: `Shokunin.Hosting.Persistence.Postgres` pins Entity Framework Core 9 (`9.0.22`) to match unmodified `WorkflowCore.Persistence.PostgreSQL 3.22.0`. If your parent `.NET 10` web app uses EF Core 10 in the same process, either run Shokunin with `Mongo`/`FileSystem` or host Shokunin as a separate process until WorkflowCore supports EF Core 10.

## 3. Desktop App Loopback HTTP Sidecar (Tauri / Electron)

`Shokunin.Hosting.Persistence.FileSystem` and `Shokunin.Auth.LocalToken` pull in zero database drivers and zero `JwtBearer` dependencies, and `Shokunin.Hosting.AspNetCore` never uses `DependencyContext.Default`, so the sidecar publishes cleanly with `PublishSingleFile=true`:

```csharp
using Shokunin.Auth.LocalToken;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.FileSystem;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5055");

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UseFileSystemPersistence(Path.Combine(appDataDir, "statecharts"))
        .UseLocalTokenAuth(perLaunchToken, actor: "user:desktop")
        .ConfigureWeb(web => web.MapApiDocs = false)
        .AddStep<LocalToolStep>("local-tool");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();
app.UseShokuninHost();
app.Run();
```

## 4. Headless In-Process Desktop / CLI / Worker App (No HTTP)

`Shokunin.Hosting` has zero `Microsoft.AspNetCore.App` and zero `FastEndpoints` dependencies. Drive `DefinitionPublisher`, `EntityCreator`, `CommandSubmitter`, and `IStatechartDispatcher` directly in-process:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shokunin.Hosting;
using Shokunin.Hosting.Persistence.FileSystem;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Entities.Domain;

var builder = Host.CreateApplicationBuilder(args);

builder.AddShokunin(shokunin =>
{
    shokunin
        .UseFileSystemPersistence(Path.Combine(appDataDir, "statecharts"))
        .UseInProcessUser(actor: "user:desktop")
        .AddStep<LocalToolStep>("local-tool");
});

using var host = builder.Build();
await host.InitializeShokuninSchemaAsync();
await host.StartAsync();

using var scope = host.Services.CreateScope();
var publisher = scope.ServiceProvider.GetRequiredService<DefinitionPublisher>();
var entities = scope.ServiceProvider.GetRequiredService<EntityCreator>();
var commands = scope.ServiceProvider.GetRequiredService<CommandSubmitter>();

// Headless in-process discovery (no HTTP server required):
var steps = host.Services.GetRequiredService<IStepDiscovery>().ListSteps(new StepDiscoveryQuery(IncludeSchemas: true));
var capabilities = host.Services.GetRequiredService<ICapabilitiesDiscovery>().GetCapabilities();
var workflows = await scope.ServiceProvider.GetRequiredService<IWorkflowDiscovery>().ListWorkflows();
```

## Workflow definitions via the Definitions catalog

Workflow definitions published through `POST /v1/definitions` (or `DefinitionPublisher.Publish`) with `kind: "workflow"` must include a `metadata` block (`displayName`, `description`, `category`, and optional `tags`, `emittedEvents`, `inputSchema`, `outputSchema`). They are automatically registered in WorkflowCore's `IWorkflowRegistry` immediately upon publish, loaded on host startup before `IWorkflowHost.Start()` and `ActivityStartupRecovery`, and surfaced through both HTTP discovery (`/v1/discovery/steps`, `/v1/discovery/steps/{logicalName}`, `/v1/discovery/workflows`, `/v1/discovery/workflows/{id}`, `/v1/discovery/capabilities`) and headless DI (`IStepDiscovery`, `IWorkflowDiscovery`, `ICapabilitiesDiscovery`). Ensure every `stepType` referenced by those workflows implements `IStepMetadata` and is registered on the host via `shokunin.AddStep<TStep>(logicalName)`.

## Parent/child entity hierarchies & seeding an example model

Every Shokunin host (`AddShokunin` / `AddShokuninWeb`) starts completely **bare bones** with zero pre-loaded domain models, and automatically wires `ParentNotificationCoordinator` as an `IEntityTransitionObserver` plus startup parent reconciliation (`ReconcileParentsAsync`) inside `ShokuninRuntimeHostedService`. Entities created with an optional `parentId` automatically propagate coalesced `child.changed` events up to their parent across all persistence bundles (PostgreSQL, MongoDB, and FileSystem).

See [`docs/entity-hierarchies.md`](entity-hierarchies.md) for authoring parent/child statecharts and `children.*` rollup guards, or seed the turnkey **Application → Module → Feature / Bug** example pack into any running host with:

```bash
./examples/hierarchy/setup.sh http://127.0.0.1:5055
```

## TypeScript client (`@satish-krishna/shokunin-client`)

See `clients/typescript/README.md` for installing `@satish-krishna/shokunin-client` from GitHub Packages npm and authenticating against either JWT/OIDC or `LocalToken` hosts with `createShokuninClient({ baseUrl, getAccessToken })`.

## Authoring & operations UI (`@satish-krishna/shokunin-studio` & `Shokunin.Studio.AspNetCore`)

Install the optional `Shokunin.Studio.AspNetCore` NuGet package and call `shokunin.AddShokuninStudio("/studio")` to serve the embedded Studio SPA directly from your ASP.NET Core Shokunin host with automatic same-origin API wiring (live-only, demo mode disabled), or embed the bare-bones `@satish-krishna/shokunin-studio` Angular 22 route module inside Dojo. See `docs/studio-integration.md` for all backend topologies, navigation customization, and embedding patterns.
