# Consuming Shokunin (Host & Studio Integration Patterns)

This guide is the single-entry handbook for teams integrating Shokunin into an external product such as **Dojo**. It pairs every **backend hosting pattern** (NuGet packages) with its matching **Studio UI pattern** (`@satish-krishna/shokunin-studio`, `@satish-krishna/shokunin-client`, or `Shokunin.Studio.AspNetCore`) so you can pick one end-to-end topology and wire both sides consistently.

> For deep dives on individual areas, see [`docs/hosting-shokunin.md`](hosting-shokunin.md), [`docs/studio-integration.md`](studio-integration.md), [`docs/persistence-stores.md`](persistence-stores.md), [`docs/authoring-steps.md`](authoring-steps.md), and [`docs/entity-hierarchies.md`](entity-hierarchies.md).

---

## 1. Choosing an Integration Pattern

| Pattern | Backend (Host) | Frontend (Studio) | Best fit for Dojo / consumers |
|---|---|---|---|
| **A. In-Process Embedded Host + Embedded Angular Studio** *(Recommended for single-deployable web apps)* | `Shokunin.Hosting.AspNetCore` mounted inside Dojo's ASP.NET Core app at `/shokunin` via `ConfigureForEmbeddedApp` + `UseCustomAuth<DojoCurrentUser>()` | `@satish-krishna/shokunin-studio` lazy-loaded inside Dojo's Angular router (`SHOKUNIN_STUDIO_CHILD_ROUTES` or `SHOKUNIN_STUDIO_ROUTES`) | Single process, shared auth & cookies, zero CORS, full Dojo branding & sidebar |
| **B. Separate Shokunin Service + Embedded Angular Studio** | Dedicated `Shokunin.Hosting.AspNetCore` service with `Postgres`/`Mongo` + `Shokunin.Auth.Jwt` | `@satish-krishna/shokunin-studio` pointing `createShokuninClient` at the service URL with Dojo's bearer token | Independent scaling, multi-app orchestration cluster, or when Dojo runs EF Core 10 in-process alongside Postgres |
| **C. Desktop App Sidecar (Tauri / Electron) + Embedded Studio** | Loopback `Shokunin.Hosting.AspNetCore` (`127.0.0.1:<port>`) + `Shokunin.Hosting.Persistence.Sqlite` or `.FileSystem` + `Shokunin.Auth.LocalToken` | `@satish-krishna/shokunin-studio` passing the per-launch loopback token in `getAccessToken` | Zero external DB containers, single-file binary (`PublishSingleFile=true`), local-first desktop workflows |
| **D. Turnkey Self-Hosted Studio SPA** | `Shokunin.Hosting.AspNetCore` + `Shokunin.Studio.AspNetCore` (`shokunin.AddShokuninStudio("/studio")`) | Served directly by the .NET host at `/studio` (no Angular host app needed) | Non-Angular hosts (React, Blazor, MVC), internal ops portals, or quick standalone admin UI |
| **E. Headless Engine or Embedded Visual Primitives** | `Shokunin.Hosting` (zero ASP.NET Core) **or** HTTP API via `@satish-krishna/shokunin-client` | Custom domain UI composing `SkStatechartFlow`, `SkWorkflowFlow`, `validateStatechart`, `simulateStatechartEvent` | Embedding a live status statechart overlay inside a Dojo task/approval detail page without exposing full Studio |

---

## 2. Package Feeds Setup

All NuGet and npm packages are published under the same SemVer tag (`vX.Y.Z`) to GitHub Packages:

### NuGet (`nuget.config`)

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="github-shokunin" value="https://nuget.pkg.github.com/satish-krishna/index.json" />
  </packageSources>
</configuration>
```

### npm (`.npmrc`)

```ini
@satish-krishna:registry=https://npm.pkg.github.com
//npm.pkg.github.com/:_authToken=${GITHUB_TOKEN}
```

### Persistence Bundle Selection (Pick Exactly One)

| Persistence Package | Backing Store | Locking | Notes |
|---|---|---|---|
| `Shokunin.Hosting.Persistence.Postgres` | PostgreSQL (EF Core 9) | Distributed Postgres advisory locks | Multi-pod ready. Pins EF Core 9 (`9.0.22`) for WorkflowCore compatibility — if your host process uses EF Core 10, choose Mongo/SQLite/FileSystem or Pattern B. |
| `Shokunin.Hosting.Persistence.Mongo` | MongoDB | Distributed Mongo leases | Multi-pod ready, zero EF Core version coupling inside `.NET 10` hosts. |
| `Shokunin.Hosting.Persistence.Sqlite` | Single-file SQLite (EF Core) | In-process lock | Zero external server, ACID single-file storage, ideal for single-node apps and desktop sidecars. |
| `Shokunin.Hosting.Persistence.FileSystem` | Local JSON/NDJSON directory | In-process lock + zero-scan parent index | Zero DB drivers, zero EF dependencies, `PublishSingleFile=true` friendly. |

---

## 3. End-to-End Pattern Recipes

### Pattern A: In-Process ASP.NET Core Host + Embedded Angular Studio (Dojo Web)

#### Backend (`Program.cs`)

Mount Shokunin under `/shokunin`, bridge Dojo's authenticated user into `ICurrentUser`, and register Dojo's domain workflow steps so they automatically appear in Studio's Guided Wizard and Discovery palette:

```csharp
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.Mongo; // or .Postgres / .Sqlite / .FileSystem

var builder = WebApplication.CreateBuilder(args);

// Dojo's existing auth, controllers, and services
builder.Services.AddAuthentication(/* ... */);
builder.Services.AddAuthorization();
builder.Services.AddControllers();

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UseMongoPersistence(builder.Configuration["Shokunin:MongoConnection"]!, "dojo_shokunin")
        .UseCustomAuth<DojoCurrentUser>()
        .ConfigureWeb(web =>
        {
            web.ConfigureForEmbeddedApp(routePrefix: "shokunin");
            // If Dojo already registers FastEndpoints, set web.ConfigureFastEndpoints = false
            // and include ShokuninWebHost.DefaultEndpointAssemblies in Dojo's AddFastEndpoints().
        })
        .AddStep<DojoNotifyStep>("dojo-notify")
        .AddStep<DojoApprovalStep>("dojo-approval");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapShokuninEndpoints();
app.Run();
```

#### Frontend (`dojo.routes.ts`)

Install `@satish-krishna/shokunin-studio`, `@satish-krishna/shokunin-client`, and peer dependencies:

```bash
npm install @satish-krishna/shokunin-studio @satish-krishna/shokunin-client @foblex/flow monaco-editor @ng-icons/core @ng-icons/lucide @spartan-ng/brain zod
```

Choose **Option A1** (Studio renders its own compact sub-nav bar via `SHOKUNIN_STUDIO_ROUTES`) or **Option A2** (Dojo owns the sidebar links via `SHOKUNIN_STUDIO_CHILD_ROUTES`):

```ts
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import {
  HttpStudioBackend,
  SHOKUNIN_STUDIO_CHILD_ROUTES, // or SHOKUNIN_STUDIO_ROUTES for built-in sub-nav
  provideShokuninStudio,
  provideShokuninStudioIcons,
} from '@satish-krishna/shokunin-studio';
import { DOJO_STARTER_TEMPLATES } from './dojo-shokunin-templates';

export const dojoShokuninRoute = {
  path: 'shokunin',
  providers: [
    provideShokuninStudio({
      mode: 'embedded',
      basePath: '/shokunin',
      backend: new HttpStudioBackend(
        createShokuninClient({
          baseUrl: '/shokunin',
          getAccessToken: () => dojoAuth.accessToken(),
        }),
        'Dojo',
      ),
      scopes: dojoAuth.shokuninScopesSignal,
      isDark: dojoTheme.isDarkSignal, // syncs Monaco Editor with Dojo's light/dark toggle
      navigation: [
        { id: 'runtime', label: 'Operations', items: ['entities', 'runs'] },
        { id: 'authoring', label: 'Design', items: ['statecharts', 'workflows'] },
      ],
      templates: DOJO_STARTER_TEMPLATES, // custom Dojo blueprints for Guided Mode
      host: {
        navigate: (path) => router.navigateByUrl(path),
        notify: (toast) => dojoToasts.show(toast),
        onEntitySelected: (id, type) => dojoTelemetry.track('entity.viewed', { id, type }),
        onDefinitionPublished: (id, version, kind) =>
          dojoTelemetry.track('definition.published', { id, version, kind }),
        onRunLaunched: (workflowId, instanceId) =>
          dojoTelemetry.track('workflow.launched', { workflowId, instanceId }),
      },
    }),
    provideShokuninStudioIcons(),
  ],
  loadChildren: () =>
    import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_CHILD_ROUTES),
};
```

---

### Pattern B: Separate Shokunin Service + Embedded Angular Studio

Use this when you want independent scaling, PostgreSQL without EF Core version conflicts in a `.NET 10` Dojo host, or multiple consumer apps sharing one orchestration cluster.

#### Backend (Dedicated Service `Program.cs`)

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
        .AddStep<DojoWebhookStep>("dojo-webhook");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();
app.UseShokuninHost();
app.Run();
```

#### Frontend (Dojo Angular Host)

Identical to Pattern A, except `createShokuninClient` points at the remote service (or Dojo's BFF reverse proxy `/api/shokunin`):

```ts
backend: new HttpStudioBackend(
  createShokuninClient({
    baseUrl: environment.shokuninApiUrl, // e.g. 'https://shokunin.internal'
    getAccessToken: () => dojoOidc.getAccessToken(),
  }),
  'Shokunin Production',
)
```

---

### Pattern C: Local-First Desktop App / Loopback Sidecar (Tauri / Electron)

For desktop editions of Dojo that run completely offline with zero containers:

#### Sidecar Host (`Program.cs`)

```csharp
using Shokunin.Auth.LocalToken;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.Sqlite; // or .FileSystem

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{sidecarPort}");

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UseSqlitePersistence($"Data Source={Path.Combine(appDataDir, "shokunin.db")}")
        .UseLocalTokenAuth(perLaunchToken, actor: "user:local")
        .ConfigureWeb(web => web.MapApiDocs = false)
        .AddStep<LocalActionStep>("local-action");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();
app.UseShokuninHost();
app.Run();
```

#### Desktop Frontend

Either mount `@satish-krishna/shokunin-studio` pointing at `http://127.0.0.1:<sidecarPort>` with `getAccessToken: () => perLaunchToken`, or pass a custom `StudioBackend` adapter over Tauri `invoke(...)` if you prefer IPC without loopback HTTP.

---

### Pattern D: Turnkey Self-Hosted Studio SPA (`Shokunin.Studio.AspNetCore`)

If a consumer does **not** use Angular (or wants an out-of-the-box operations portal served directly by the Shokunin backend), install `Shokunin.Studio.AspNetCore` and add one line:

```csharp
using Shokunin.Studio.AspNetCore;

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UseSqlitePersistence($"Data Source={dbPath}")
        .UseJwtAuth(builder.Configuration.GetSection("Security"))
        .AddShokuninStudio("/studio");
});
```

`Shokunin.Studio.AspNetCore` serves the embedded production Studio bundle at `/studio`, injects `window.__SHOKUNIN_STUDIO_CONFIG__` pointing at the host's live API prefix with demo mode disabled, and works with `PublishSingleFile=true`.

---

### Pattern E: Headless In-Process Engine & Composed Visual Primitives

#### Backend (No HTTP Server)

Use `Shokunin.Hosting` (zero `AspNetCore` / `FastEndpoints` dependencies) in CLI tools, background workers, or tests:

```csharp
builder.AddShokunin(shokunin =>
{
    shokunin
        .UseFileSystemPersistence(dataDir)
        .UseInProcessUser(actor: "system:worker")
        .AddStep<MyDomainStep>("my-step");
});
```

Drive `DefinitionPublisher`, `EntityCreator`, `CommandSubmitter`, `IStepDiscovery`, and `IWorkflowDiscovery` directly from DI.

#### Frontend (Embedded Primitives Inside Custom Dojo Pages)

If Dojo wants to display a live, read-only statechart lifecycle diagram on an existing **Approval Detail** or **Ticket** page without mounting full Studio routes, import the standalone primitives directly:

```ts
import {
  SkStatechartFlow,
  layoutStatechartGraph,
  simulateStatechartEvent,
  validateStatechart,
} from '@satish-krishna/shokunin-studio';
```

Render `<sk-statechart-flow [definition]="sc" [layout]="layout" [activeState]="entity.state" [visitedStates]="visited" [readonly]="true" />` directly inside any Dojo component.

---

## 4. Branding, Theming & Guided Templates in Dojo

### 1. Stylesheets & Tailwind v4 (`angular.json` + `src/styles.css`)

```json
"styles": [
  "node_modules/@foblex/flow/styles/default.scss",
  "node_modules/monaco-editor/min/vs/editor/editor.main.css",
  "node_modules/@satish-krishna/shokunin-studio/styles.css",
  "src/styles.css"
],
"loader": { ".ttf": "file" },
"allowedCommonJsDependencies": ["@dagrejs/dagre"]
```

```css
/* Dojo src/styles.css */
@source "../node_modules/@satish-krishna/shokunin-studio";
```

### 2. Inheriting Dojo's Brand Palette

`@satish-krishna/shokunin-studio` ships **zero hardcoded brand colors**. All SpartanNG primitives, Guided wizards, Entity forms, and `@foblex/flow` graphs read directly from Dojo's `:root` and `:root.dark` CSS custom properties:

* **Surfaces & text**: `--background`, `--foreground`, `--card`, `--card-foreground`, `--popover`, `--popover-foreground`
* **Brand & accents**: `--primary`, `--primary-foreground`, `--secondary`, `--secondary-foreground`, `--muted`, `--muted-foreground`, `--border`, `--input`, `--ring`
* **Status semantics**: `--destructive`, `--destructive-foreground`, `--success`, `--success-foreground`, `--warning`, `--warning-foreground`, and optional `--info` (falls back to `--primary`)
* **Shape & typography**: `--radius`, `--font-sans`

### 3. Light/Dark Mode Sync (Including Monaco)

* Toggling `.dark` on `<html>` immediately flips every Studio screen and `@foblex/flow` diagram.
* Pass `isDark: dojoTheme.isDarkSignal` to `provideShokuninStudio(...)` so Monaco Editor switches cleanly between `vs` and `vs-dark`. If omitted in `mode: 'embedded'`, `PreferencesService` automatically observes `.dark` on `document.documentElement`.

### 4. Injecting Dojo Starter Blueprints into Guided Mode

The published `@satish-krishna/shokunin-studio` library ships strictly bare-bones (only **Start Blank**) with zero demo data. Supply Dojo's own domain blueprints via `provideShokuninStudio({ templates })` so business users see curated templates (e.g., *Change Request*, *Approval Flow*, *Onboarding Pipeline*) on Step 1 of Guided Mode, while keeping Shokunin 100% domain-agnostic.

### 5. Full-Height Layout Contract

Studio screens fill 100% of available height and scroll internally (Guided form, Catalog rail, Monaco) with zero outer scrollbars. Wrap Dojo's `<router-outlet />` container with:

```css
.dojo-main-stage {
  display: flex;
  flex-direction: column;
  flex: 1 1 0%;
  min-height: 0;
  height: 100%;
  overflow: hidden;
}
```
