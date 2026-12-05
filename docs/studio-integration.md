# Shokunin Studio UI Integration Guide

Shokunin Studio (`@satish-krishna/shokunin-studio`) is an Angular 22 authoring and operations UI built on `satish-krishna/angular-jig` with `@foblex/flow` visual graph builders and `monaco-editor` Raw/Split/Diff mode. It ships both as a standalone web application (`ui/`) and as a publishable Angular Package Format (APF) library (`@satish-krishna/shokunin-studio`) for embedding inside Dojo or any Angular 22 host.

## Backend Hosting Topologies

Shokunin does **not** need to be hosted as a separate remote service to use the UI. Choose the backend topology that matches your host application (see [`docs/hosting-shokunin.md`](hosting-shokunin.md) for server-side composition) and pass the corresponding `baseUrl` and token provider to `createShokuninClient`:

| Integration topology | Backend setup | `createShokuninClient` config | Best fit |
| --- | --- | --- | --- |
| In-process web host (e.g. Dojo ASP.NET Core) | `Shokunin.Hosting.AspNetCore` with `ConfigureForEmbeddedApp(routePrefix: "shokunin")` and `UseCustomAuth<TCurrentUser>()` | `baseUrl: '/shokunin'`, host auth token or same-origin cookie | Single deployable web app with shared auth and zero CORS setup |
| Desktop loopback sidecar (Tauri / Electron) | `Shokunin.Hosting.AspNetCore` + `Shokunin.Hosting.Persistence.FileSystem` + `Shokunin.Auth.LocalToken` on `127.0.0.1:<port>` | `baseUrl: 'http://127.0.0.1:<port>'`, per-launch loopback token | Local-first desktop apps with zero external database dependencies |
| Separate remote Shokunin service | Standalone `Shokunin.Hosting.AspNetCore` + `Postgres`/`Mongo` + `Shokunin.Auth.Jwt` | `baseUrl: 'https://shokunin.internal'`, OIDC bearer token | Shared multi-team orchestration cluster or when the host uses EF Core 10 in-process with Postgres |
| Interactive Demo / Offline Studio | None (in-memory `DemoStudioBackend`) | Default when `backend` is omitted from `provideShokuninStudio` | Local UI prototyping, demos, and design reviews without a running backend |
| Custom transport adapter | Any backend or IPC bridge (e.g. Tauri `invoke`) | Implement the `StudioBackend` interface and pass it to `provideShokuninStudio({ backend })` | Non-HTTP transports or custom host middleware |

Note on EF Core versions when embedding in-process: `Shokunin.Hosting.Persistence.Postgres` pins EF Core 9 for WorkflowCore compatibility. If a `.NET 10` host already uses EF Core 10 in the same process, pair embedded Shokunin with `Shokunin.Hosting.Persistence.Mongo` or `.FileSystem`, or run Shokunin as a separate process.

## Frontend Embedding Patterns

`@satish-krishna/shokunin-studio` supports three frontend integration patterns depending on how much navigation chrome the host owns.

### Pattern 1: Self-Contained Route Subtree (`SHOKUNIN_STUDIO_ROUTES`)

Mount `SHOKUNIN_STUDIO_ROUTES` under any route prefix in the host router. This wraps the five Studio screens in `StudioShell`, which renders a compact relative sub-navigation strip (`statecharts`, `workflows`, `entities`, `runs`, `settings`), displays the active backend status badge, omits the standalone sidebar/topbar chrome, and delegates toast notifications to `host.notify` when supplied.

```ts
import { provideIcons } from '@ng-icons/core';
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import {
  HttpStudioBackend,
  SHOKUNIN_STUDIO_ICONS,
  SHOKUNIN_STUDIO_ROUTES,
  provideShokuninStudio,
} from '@satish-krishna/shokunin-studio';

export const dojoRoutes = [
  {
    path: 'shokunin',
    providers: [
      provideShokuninStudio({
        mode: 'embedded',
        basePath: '/shokunin',
        backend: new HttpStudioBackend(
          createShokuninClient({
            baseUrl: '/shokunin',
            getAccessToken: () => auth.token(),
          }),
          'Dojo Shokunin',
        ),
        scopes: auth.shokuninScopesSignal,
        host: {
          navigate: (path) => router.navigateByUrl(path),
          notify: (toast) => dojoToasts.push(toast),
          onEntitySelected: (entityId, entityType) => telemetry.trackEntity(entityId, entityType),
          onDefinitionPublished: (id, version, kind) => telemetry.trackPublish(id, version, kind),
          onRunLaunched: (workflowId, instanceId) => telemetry.trackRun(workflowId, instanceId),
        },
      }),
      provideIcons(SHOKUNIN_STUDIO_ICONS),
    ],
    loadChildren: () =>
      import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES),
  },
];
```

### Pattern 2: Host-Owned Sidebar Navigation (`SHOKUNIN_STUDIO_CHILD_ROUTES`)

If Dojo renders the five navigation entries (`Statecharts`, `Workflows`, `Entities`, `Runs`, `Settings`) directly inside Dojo's own sidebar, mount `SHOKUNIN_STUDIO_CHILD_ROUTES` instead of `SHOKUNIN_STUDIO_ROUTES`. This omits `StudioShell`'s sub-navigation bar so each screen renders directly inside Dojo's content pane, while still using `provideShokuninStudio(...)` for backend, scopes, and cross-screen navigation.

```ts
{
  path: 'shokunin',
  providers: [
    provideShokuninStudio({ mode: 'embedded', basePath: '/shokunin', backend, scopes, host }),
    provideIcons(SHOKUNIN_STUDIO_ICONS),
  ],
  loadChildren: () =>
    import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_CHILD_ROUTES),
}
```

### Pattern 3: Composing Individual Primitives & Core Engine Helpers

Hosts that want to embed only a read-only statechart overlay, workflow canvas, or JSON validator inside a domain-specific screen (such as a Dojo task or approval detail page) can import the standalone primitives and core utilities directly from `@satish-krishna/shokunin-studio`:

- Visual canvases: `SkStatechartFlow`, `SkWorkflowFlow`
- Monaco components: `SkMonacoEditor`, `SkMonacoDiff`, `SkMonacoLoader`
- Engine-parity domain helpers: `validateStatechart`, `validateWorkflow`, `buildStatechartJsonSchema`, `buildWorkflowJsonSchema`, `simulateStatechartEvent`, `evaluateJmesGuard`, `layoutStatechartGraph`, `layoutWorkflowGraph`

## Hosting Studio Directly from an ASP.NET Core Shokunin Host (`Shokunin.Studio.AspNetCore`)

If you want a Shokunin ASP.NET Core host (standalone web service, embedded web host, or desktop loopback sidecar) to serve the Studio UI directly without deploying a separate frontend container, install the optional **`Shokunin.Studio.AspNetCore`** NuGet package and call `AddShokuninStudio(basePath)`:

```csharp
using Shokunin.Auth.Jwt;
using Shokunin.Hosting;
using Shokunin.Hosting.AspNetCore;
using Shokunin.Hosting.Persistence.Postgres;
using Shokunin.Studio.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddShokuninWeb(shokunin =>
{
    shokunin
        .UsePostgresPersistence(builder.Configuration["Workflows:ConnectionString"]!)
        .UseJwtAuth(builder.Configuration.GetSection("Security"))
        .AddShokuninStudio("/studio");
});

var app = builder.Build();
await app.InitializeShokuninSchemaAsync();
app.UseShokuninHost(); // automatically maps /studio alongside /v1/*
app.Run();
```

`Shokunin.Studio.AspNetCore` embeds the production Angular bundle inside the NuGet assembly (compatible with `PublishSingleFile=true`), rewrites `<base href="/studio/">`, serves immutable cache headers on hashed JS/CSS/worker chunks, provides SPA fallback for deep links (`/studio/entities`, `/studio/workflows`), and injects `window.__SHOKUNIN_STUDIO_CONFIG__` so Studio automatically connects to the host's own API prefix (`WebOptions.RoutePrefix`). Static SPA assets under `basePath` load anonymously by default (`AllowAnonymousStaticAssets = true`) while all `/v1/*` API endpoints remain strictly authenticated.

## Host Context Contract (`provideShokuninStudio`)

`provideShokuninStudio(config)` configures the `SHOKUNIN_HOST_CONTEXT` injection token. `backend`, `scopes`, `mode`, and `navigation` all accept either a static value or an Angular `Signal<T>` so Dojo can switch environments, rotate sessions, reorder navigation, or update user scopes reactively without remounting Studio:

- `mode`: `'standalone' | 'embedded' | Signal<'standalone' | 'embedded'>` — controls whether the standalone shell chrome is rendered.
- `backend`: `StudioBackend | Signal<StudioBackend>` — active data adapter (`HttpStudioBackend`, `DemoStudioBackend`, or a custom implementation). Changing the signal automatically re-runs `/v1/discovery/*` bootstrap and updates Monaco's JSON schemas.
- `basePath`: `string` — route prefix owned by the host (for example `'/shokunin'`), used when cross-navigating between Entities, Runs, Statecharts, and Workflows.
- `navigation`: `readonly StudioNavGroup[] | Signal<readonly StudioNavGroup[]>` — controls section grouping and item ordering in both the standalone sidebar and embedded `StudioShell`. Defaults to `DEFAULT_STUDIO_NAVIGATION` (**Runtime**: `entities`, `runs`; **Authoring**: `statecharts`, `workflows`; `settings`), and Dojo can supply any custom ordering (for example `[{ id: 'ops', items: ['entities', 'statecharts', 'workflows', 'runs'] }]`).
- `scopes`: `ReadonlySet<ShokuninScope> | Signal<ReadonlySet<ShokuninScope>>` — capability-gates publish, entity write, and command submission controls (`definitions:read`, `definitions:publish`, `entities:read`, `entities:write`, `commands:submit`, `commands:read`).
- `host`: optional `ShokuninHostCallbacks` (`navigate`, `notify`, `onEntitySelected`, `onDefinitionPublished`, `onRunLaunched`). When `host.notify` is provided, `StudioShell` suppresses its local toast stack so notifications flow through the host's native toast system.

## Host Styles, Theme Tokens, and Layout Requirements

Install `@satish-krishna/shokunin-studio` and its peer dependencies from GitHub Packages (`https://npm.pkg.github.com`):

```bash
npm install @satish-krishna/shokunin-studio @satish-krishna/shokunin-client @foblex/flow monaco-editor @ng-icons/core @ng-icons/lucide @spartan-ng/brain zod
```

Add the Foblex Flow, Monaco, and Studio host stylesheets, the `.ttf` file loader (for Monaco codicons), and `@dagrejs/dagre` CommonJS allowance in the host's `angular.json`:

```json
"styles": [
  "node_modules/@foblex/flow/styles/default.scss",
  "node_modules/monaco-editor/min/vs/editor/editor.main.css",
  "node_modules/@satish-krishna/shokunin-studio/styles.css",
  "src/styles.css"
],
"loader": {
  ".ttf": "file"
},
"allowedCommonJsDependencies": [
  "@dagrejs/dagre"
]
```

If the host uses Tailwind CSS v4 (such as Dojo / `angular-jig`), add one `@source` line to the host `src/styles.css` so Tailwind scans utility classes inside the packaged primitives:

```css
@source "../node_modules/@satish-krishna/shokunin-studio";
```

**Theme tokens and full-height container contract**:

- Studio reads the host's `:root` and `:root.dark` semantic CSS variables (`--background`, `--foreground`, `--card`, `--border`, `--primary`, `--muted`, `--destructive`, `--success`, `--warning`, `--radius`) and automatically syncs Monaco between `vs` and `vs-dark`.
- Studio screens fill 100% of available vertical height with zero outer/rail scrollbars while Monaco scrolls internally. Ensure the host container around `<router-outlet />` is a constrained flex column (`display: flex; flex-direction: column; flex: 1 1 0%; min-height: 0; height: 100%; overflow: hidden;`).

## Monaco Web Workers

`@satish-krishna/shokunin-studio` bundles `fesm2022/editor.worker.js` and `fesm2022/json.worker.js` alongside its FESM2022 entry point. Angular's esbuild builder resolves `new Worker(new URL('./json.worker.js', import.meta.url), { type: 'module' })` automatically with zero extra host configuration. If your host already configures `globalThis.MonacoEnvironment`, `SkMonacoLoader` detects it and leaves the host configuration untouched.

## Packaging & Publishing

- **CI publishing**: Pushing a SemVer tag `vX.Y.Z` (or running `.github/workflows/publish-packages.yml` manually) builds and publishes all Shokunin NuGet packages, `@satish-krishna/shokunin-client`, and `@satish-krishna/shokunin-studio` together at the same version.
- **Local package testing**: Run `npm run build:lib` from `ui/` to build `ui/dist/shokunin-studio-pkg`, then pack or link it locally into a host repo via `npm pack ./dist/shokunin-studio-pkg`.
