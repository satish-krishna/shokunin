# @satish-krishna/shokunin-studio

Bare-bones Angular 22 authoring and operations UI library for Shokunin (Entity Inspector with parent/child hierarchy navigation, Statechart Studio, Workflow Studio, Workflow Runs & Command Receipts, and Studio Settings), built with `@foblex/flow` and `monaco-editor`.

The package ships **domain-agnostic** with zero seeded demo models: it defaults to `HttpStudioBackend` and omits any in-memory demo store unless a host explicitly passes `demoBackendFactory` to `provideShokuninStudio(...)`.

## Installation

Configure npm to pull `@satish-krishna` packages from GitHub Packages (`https://npm.pkg.github.com`), then install the package and its peer dependencies:

```bash
npm install @satish-krishna/shokunin-studio @satish-krishna/shokunin-client @foblex/flow monaco-editor @ng-icons/core @ng-icons/lucide @spartan-ng/brain zod
```

## Host Styles & Build Config (`angular.json`)

Add the Flow, Monaco, and Studio host stylesheets to your Angular app's `styles` array and configure `.ttf` loading for Monaco codicons:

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

If your host app uses Tailwind CSS v4 (such as Dojo), add one `@source` line to your host `src/styles.css` so Tailwind generates utility classes referenced inside the packaged primitives:

```css
@source "../node_modules/@satish-krishna/shokunin-studio";
```

## Mounting in Dojo (or any Angular 22 Host)

Register `provideShokuninStudio(...)` and `provideShokuninStudioIcons()` on the parent route and lazy-load `SHOKUNIN_STUDIO_ROUTES` (includes the compact embedded sub-navigation bar and toast stack) or `SHOKUNIN_STUDIO_CHILD_ROUTES` (if your host renders the five links directly in its own sidebar):

```ts
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import {
  HttpStudioBackend,
  SHOKUNIN_STUDIO_ROUTES,
  provideShokuninStudio,
  provideShokuninStudioIcons,
} from '@satish-krishna/shokunin-studio';

export const routes = [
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
        },
      }),
      provideShokuninStudioIcons(),
    ],
    loadChildren: () =>
      import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES),
  },
];
```

## Integration Patterns

- **Backend topologies**: Shokunin does not need to be hosted remotely. Point `createShokuninClient` at an in-process ASP.NET Core host (`ConfigureForEmbeddedApp(routePrefix: "shokunin")` with `baseUrl: '/shokunin'`), a desktop loopback sidecar (`127.0.0.1` + `Shokunin.Auth.LocalToken`), a remote JWT/OIDC host, or pass a custom `StudioBackend` implementation (e.g. Tauri IPC).
- **Route embedding**: Use `SHOKUNIN_STUDIO_ROUTES` for the built-in compact `StudioShell` sub-navigation and fallback toast stack, or `SHOKUNIN_STUDIO_CHILD_ROUTES` if your host renders the five Studio links directly in its own sidebar.
- **Component embedding**: Import `SkStatechartFlow`, `SkWorkflowFlow`, `SkMonacoEditor`, `SkMonacoDiff`, `validateStatechart`, `validateWorkflow`, `evaluateJmesGuard`, or `simulateStatechartEvent` directly to embed canvases or diagnostics inside custom host pages.
- **Reactive host context**: `provideShokuninStudio` accepts static values or Angular `Signal`s for `mode`, `backend`, `scopes`, `navigation`, `templates` (custom starter blueprints for Guided mode; defaults to **Start Blank** only), and `isDark` (syncs Monaco Editor with host light/dark mode), plus optional `demoBackendFactory` and `host` callbacks (`navigate`, `notify`, `onEntitySelected`, `onDefinitionPublished`, `onRunLaunched`).
- **Theming & host branding**: The package ships zero hardcoded colors (`styles.css` defines layout only). All primitives, Guided wizards, and `@foblex/flow` graphs inherit your host's `:root` / `:root.dark` semantic CSS variables (`--background`, `--foreground`, `--card`, `--popover`, `--primary`, `--secondary`, `--muted`, `--border`, `--input`, `--ring`, `--destructive`, `--success`, `--warning`, optional `--info`, `--radius`, `--font-sans`). In `embedded` mode, Monaco automatically tracks either `provideShokuninStudio({ isDark })` or `.dark` on `document.documentElement`.
- **Full-height layout & Monaco workers**: Give the host `<router-outlet />` container `display: flex; flex-direction: column; flex: 1 1 0%; min-height: 0; height: 100%; overflow: hidden` so Studio fills available vertical height without outer scrollbars while Monaco scrolls internally. Bundled `fesm2022/editor.worker.js` and `fesm2022/json.worker.js` resolve automatically under Angular esbuild, and any pre-existing `globalThis.MonacoEnvironment` is preserved.
