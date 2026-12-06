# Shokunin Studio UI Integration Guide

Shokunin Studio (`@satish-krishna/shokunin-studio`) is an Angular 22 authoring and operations UI built on `satish-krishna/angular-jig` with `@foblex/flow` visual graph builders and `monaco-editor` Raw/Split/Diff mode. It ships both as a standalone web application (`ui/`) and as a bare-bones Angular Package Format (APF) library (`@satish-krishna/shokunin-studio`) for embedding inside Dojo or any Angular 22 host.

![Shokunin Studio Entity Inspector showing the Application -> Module -> Feature/Bug hierarchy](images/studio-entities-hierarchy.png)

## Bare-Bones Library Guarantee

The published `@satish-krishna/shokunin-studio` library ships **100% bare bones** — it defaults to `HttpStudioBackend`, contains zero seeded domain models, excludes `DemoStudioBackend` from the APF bundle (enforced mechanically by `ui/package/build-lib.mjs`), and hides the demo store toggle in Settings unless a host explicitly supplies `demoBackendFactory`.

The standalone interactive demo backend (`ui/src/demo/demo-studio-backend.ts`) is wired only in standalone `ui/src/app/app.config.ts` when running `ng serve` locally without an injected `window.__SHOKUNIN_STUDIO_CONFIG__.apiBaseUrl`. When served by `Shokunin.Studio.AspNetCore`, Studio connects directly to the host's live API with demo mode disabled.

## Screens & Capabilities

- **Entity Inspector (`/entities`)**: Lists root and child entities (`↳` child indicator), supports creating entities with an optional `parentId`, displays clickable `Parent: <id>` navigation and a live `Direct Children` rollup card (`GET /v1/entities/{id}/children/summary`), renders a read-only pinned-version `@foblex/flow` statechart overlay, dispatches idempotent commands (blocking reserved `activity.*` and `child.*` events), and shows the chronological transition audit log.
- **Statechart Studio (`/statecharts`)**: Visual `@foblex/flow` graph builder + bidirectional Monaco Raw/Split/Diff editor, Discovery JSON Schema autocomplete, engine-parity validation (`C16`, `C17` with `children.*` and `data.*` support, `C22`, `C32`), and a JMESPath guard simulator supporting parenthesized `children.*` coalescing expressions.
- **Workflow Studio (`/workflows`)**: Visual `@foblex/flow` DAG and container builder (`foreach`, `if`, `while`, `parallel`, `recur`, `schedule` plus multi-outcome routing ports), Discovery step palette, and `C1`–`C13` diagnostics.
- **Runs & Receipts (`/runs`)**: Workflow instance and command receipt lookup (`GET /v1/instances/{id}`, `GET /v1/commands/{id}`), execution pointer trace, and Monaco JSON inspection.
- **Studio Settings (`/settings`)**: Theme selector, compact table preference, host mode preview, and live Shokunin host connection configuration.

![Shokunin Studio Statechart Builder showing the application statechart and child.changed guards](images/studio-statechart-builder.png)

![Shokunin Studio Workflow Builder showing run-ci-pipeline with outcome ports and nested containers](images/studio-workflow-builder.png)

## Backend Hosting Topologies

Shokunin does **not** need to be hosted as a separate remote service to use the UI. Choose the backend topology that matches your host application (see [`docs/hosting-shokunin.md`](hosting-shokunin.md) for server-side composition) and pass the corresponding `baseUrl` and token provider to `createShokuninClient`:

| Integration topology | Backend setup | `createShokuninClient` config | Best fit |
| --- | --- | --- | --- |
| In-process web host (e.g. Dojo ASP.NET Core) | `Shokunin.Hosting.AspNetCore` with `ConfigureForEmbeddedApp(routePrefix: "shokunin")` and `UseCustomAuth<TCurrentUser>()` | `baseUrl: '/shokunin'`, host auth token or same-origin cookie | Single deployable web app with shared auth and zero CORS setup |
| Desktop loopback sidecar (Tauri / Electron) | `Shokunin.Hosting.AspNetCore` + `Shokunin.Hosting.Persistence.FileSystem` + `Shokunin.Auth.LocalToken` on `127.0.0.1:<port>` | `baseUrl: 'http://127.0.0.1:<port>'`, per-launch loopback token | Local-first desktop apps with zero external database dependencies |
| Separate remote Shokunin service | Standalone `Shokunin.Hosting.AspNetCore` + `Postgres`/`Mongo` + `Shokunin.Auth.Jwt` | `baseUrl: 'https://shokunin.internal'`, OIDC bearer token | Shared multi-team orchestration cluster or when the host uses EF Core 10 in-process with Postgres |
| Standalone local UI development (`ui/`) | None (opt-in `ui/src/demo/demo-studio-backend.ts`) | Wired only in standalone `app.config.ts` when no `apiBaseUrl` is injected | Local UI prototyping and visual walkthroughs without a running backend |
| Custom transport adapter | Any backend or IPC bridge (e.g. Tauri `invoke`) | Implement the `StudioBackend` interface and pass it to `provideShokuninStudio({ backend })` | Non-HTTP transports or custom host middleware |

Note on EF Core versions when embedding in-process: `Shokunin.Hosting.Persistence.Postgres` pins EF Core 9 for WorkflowCore compatibility. If a `.NET 10` host already uses EF Core 10 in the same process, pair embedded Shokunin with `Shokunin.Hosting.Persistence.Mongo` or `.FileSystem`, or run Shokunin as a separate process.

## Frontend Embedding Patterns

`@satish-krishna/shokunin-studio` supports three frontend integration patterns depending on how much navigation chrome the host owns.

### Pattern 1: Self-Contained Route Subtree (`SHOKUNIN_STUDIO_ROUTES`)

Mount `SHOKUNIN_STUDIO_ROUTES` under any route prefix in the host router. This wraps the five Studio screens in `StudioShell`, which renders a compact relative sub-navigation strip (`entities`, `runs`, `statecharts`, `workflows`, `settings`), displays the active backend status badge, omits the standalone sidebar/topbar chrome, and delegates toast notifications to `host.notify` when supplied.

```ts
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import {
  HttpStudioBackend,
  SHOKUNIN_STUDIO_ROUTES,
  provideShokuninStudio,
  provideShokuninStudioIcons,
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
      provideShokuninStudioIcons(),
    ],
    loadChildren: () =>
      import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES),
  },
];
```

### Pattern 2: Host-Owned Sidebar Navigation (`SHOKUNIN_STUDIO_CHILD_ROUTES`)

If Dojo renders the five navigation entries (`Entities`, `Runs`, `Statecharts`, `Workflows`, `Settings`) directly inside Dojo's own sidebar, mount `SHOKUNIN_STUDIO_CHILD_ROUTES` instead of `SHOKUNIN_STUDIO_ROUTES`. This omits `StudioShell`'s sub-navigation bar so each screen renders directly inside Dojo's content pane, while still using `provideShokuninStudio(...)` for backend, scopes, and cross-screen navigation.

```ts
{
  path: 'shokunin',
  providers: [
    provideShokuninStudio({ mode: 'embedded', basePath: '/shokunin', backend, scopes, host }),
    provideShokuninStudioIcons(),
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

`Shokunin.Studio.AspNetCore` embeds the production Angular bundle inside the NuGet assembly (compatible with `PublishSingleFile=true`), rewrites `<base href="/studio/">`, serves immutable cache headers on hashed JS/CSS/worker chunks, provides SPA fallback for deep links (`/studio/entities`, `/studio/workflows`), and injects `window.__SHOKUNIN_STUDIO_CONFIG__` so Studio connects directly to the host's live API prefix (`WebOptions.RoutePrefix`) with demo mode disabled. Static SPA assets under `basePath` load anonymously by default (`AllowAnonymousStaticAssets = true`) while all `/v1/*` API endpoints remain strictly authenticated.

## Host Context Contract (`provideShokuninStudio`)

`provideShokuninStudio(config)` configures the `SHOKUNIN_HOST_CONTEXT` injection token. `backend`, `scopes`, `mode`, `navigation`, `templates`, and `isDark` all accept either a static value or an Angular `Signal<T>` so Dojo can switch environments, rotate sessions, reorder navigation, inject domain starter templates, sync light/dark mode, or update user scopes reactively without remounting Studio:

- `mode`: `'standalone' | 'embedded' | Signal<'standalone' | 'embedded'>` — controls whether the standalone shell chrome is rendered.
- `backend`: `StudioBackend | Signal<StudioBackend>` — active data adapter (`HttpStudioBackend` by default, or a custom implementation). Changing the signal automatically re-runs `/v1/discovery/*` bootstrap and updates Monaco's JSON schemas.
- `demoBackendFactory`: optional `(() => StudioBackend) | null` — defaults to `null` (bare bones). Supply a factory only if your host explicitly wants an opt-in in-memory demo store in Settings.
- `basePath`: `string` — route prefix owned by the host (for example `'/shokunin'`), used when cross-navigating between Entities, Runs, Statecharts, and Workflows.
- `navigation`: `readonly StudioNavGroup[] | Signal<readonly StudioNavGroup[]>` — controls section grouping and item ordering in both the standalone sidebar and embedded `StudioShell`. Defaults to `DEFAULT_STUDIO_NAVIGATION` (**Runtime**: `entities`, `runs`; **Authoring**: `statecharts`, `workflows`; `settings`), and Dojo can supply any custom ordering (for example `[{ id: 'ops', items: ['entities', 'statecharts', 'workflows', 'runs'] }]`).
- `templates`: `StudioTemplateCatalog | Signal<StudioTemplateCatalog>` — optional domain-specific starter blueprints shown in Guided mode when clicking **New**. Defaults to `DEFAULT_STUDIO_TEMPLATES` (**Start Blank** only) so the published library ships with zero domain-specific models.
- `isDark`: `boolean | Signal<boolean>` — optional host-owned dark-mode flag so Monaco Editor (`vs` / `vs-dark`) stays synchronized with the host's theme switcher. Even if omitted in `embedded` mode, `PreferencesService` automatically observes `.dark` on `document.documentElement`.
- `scopes`: `ReadonlySet<ShokuninScope> | Signal<ReadonlySet<ShokuninScope>>` — capability-gates publish, entity write, and command submission controls (`definitions:read`, `definitions:publish`, `entities:read`, `entities:write`, `commands:submit`, `commands:read`).
- `host`: optional `ShokuninHostCallbacks` (`navigate`, `notify`, `onEntitySelected`, `onDefinitionPublished`, `onRunLaunched`). When `host.notify` is provided, `StudioShell` suppresses its local toast stack so notifications flow through the host's native toast system.

## Host Styles, Theming & Branding (Dojo Integration)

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

### Branding with Host Semantic CSS Tokens

`@satish-krishna/shokunin-studio` ships **zero hardcoded brand colors** (`ui/package/styles.css` only declares layout sizing). Every SpartanNG primitive, Guided wizard, Entity form, and `@foblex/flow` node/edge reads directly from your host's `:root` and `:root.dark` CSS custom properties, so Studio inherits Dojo's exact brand palette, typography, and border radius automatically.

Define the following semantic tokens in your host stylesheet (both light `:root` and dark `:root.dark`):

| Token(s) | Used by Shokunin Studio for |
| --- | --- |
| `--background`, `--foreground` | Page canvas, Monaco container background, default text |
| `--card`, `--card-foreground` | Guided wizard panels, catalog rail, flow nodes, inspector cards |
| `--popover`, `--popover-foreground` | Select menus and dialogs |
| `--primary`, `--primary-foreground` | Primary buttons ("Approve & Publish", active stepper pill), selected flow node border & port highlights |
| `--secondary`, `--secondary-foreground` | Secondary buttons, completed stepper pills, catalog active item, subtle badges |
| `--muted`, `--muted-foreground` | Helper descriptions, flow edge labels, container group tint |
| `--border`, `--input`, `--ring` | Card/node borders, form inputs, focus rings |
| `--destructive`, `--destructive-foreground` | Error badges (`C1–C32`), delete actions, invalid-edge highlights |
| `--success`, `--success-foreground` | Clean validation badge, active/visited state highlights |
| `--warning`, `--warning-foreground` | Local `Draft` badges, warning diagnostics, SLA timer badges |
| `--info` *(optional)* | Container group pill and compensation tag in Workflow Flow (falls back to `--primary` if omitted) |
| `--radius`, `--font-sans` | Corner radius and font family across all Studio controls |

> **Accessibility tip**: Make sure every foreground/background token pair (`--foreground`/`--background`, `--primary-foreground`/`--primary`, `--muted-foreground`/`--card`) clears WCAG AA contrast (4.5:1 for text, 3:1 for focus rings) in both light and dark themes.

### Syncing Light/Dark Mode (Including Monaco)

1. **CSS primitives & Flow canvases** flip immediately whenever Dojo toggles the `.dark` class on `<html>`.
2. **Monaco Editor (`vs` vs `vs-dark`)** stays in sync automatically in two ways:
   - **Recommended**: pass your host's reactive dark-mode signal to `provideShokuninStudio({ mode: 'embedded', isDark: dojoTheme.isDark })`.
   - **Zero-config fallback**: when `mode` is `'embedded'` and `isDark` is omitted, `PreferencesService` observes the `class` attribute on `document.documentElement` via `MutationObserver` and switches Monaco automatically whenever `.dark` is toggled.

### Injecting Domain Starter Blueprints into Guided Mode

Because `@satish-krishna/shokunin-studio` ships bare-bones (only **Start Blank**), hosts like Dojo can supply domain-specific starter templates for Guided Statechart and Workflow authoring without bundling them in Shokunin:

```ts
provideShokuninStudio({
  mode: 'embedded',
  basePath: '/shokunin',
  backend,
  scopes: auth.shokuninScopesSignal,
  isDark: theme.isDarkSignal,
  templates: {
    statecharts: [
      {
        id: 'dojo-approval',
        name: 'Change Approval',
        description: 'Standard Dojo approval lifecycle with 24h escalation.',
        category: 'Governance',
        create: () => ({ id: 'change-approval', definition: myApprovalStatechart }),
      },
    ],
    workflows: [],
  },
  host: { navigate, notify },
});
```

### Full-Height Container Contract

Studio screens fill 100% of available vertical height with zero outer/rail scrollbars while Guided forms, Catalog rails, and Monaco scroll internally. Ensure the host container around `<router-outlet />` is a constrained flex column (`display: flex; flex-direction: column; flex: 1 1 0%; min-height: 0; height: 100%; overflow: hidden;`).

## Monaco Web Workers

`@satish-krishna/shokunin-studio` bundles `fesm2022/editor.worker.js` and `fesm2022/json.worker.js` alongside its FESM2022 entry point. Angular's esbuild builder resolves `new Worker(new URL('./json.worker.js', import.meta.url), { type: 'module' })` automatically with zero extra host configuration. If your host already configures `globalThis.MonacoEnvironment`, `SkMonacoLoader` detects it and leaves the host configuration untouched.

## Packaging & Publishing

- **CI publishing**: Pushing a SemVer tag `vX.Y.Z` (or running `.github/workflows/publish-packages.yml` manually) builds and publishes all Shokunin NuGet packages, `@satish-krishna/shokunin-client`, and `@satish-krishna/shokunin-studio` together at the same version.
- **Local package testing**: Run `npm run build:lib` from `ui/` to build and verify `ui/dist/shokunin-studio-pkg` (including the automated check confirming zero demo code leaked into the APF bundle), then pack or link it locally into a host repo via `npm pack ./dist/shokunin-studio-pkg`.
