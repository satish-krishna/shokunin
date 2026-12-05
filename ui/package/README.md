# @satish-krishna/shokunin-studio

Angular 22 authoring and operations UI module for Shokunin (Statechart Studio, Workflow Studio, Entity Inspector, Workflow Runs & Command Receipts, and Studio Settings), built with `@foblex/flow` and `monaco-editor`.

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

Register `provideShokuninStudio(...)` and `provideIcons(SHOKUNIN_STUDIO_ICONS)` on the parent route and lazy-load `SHOKUNIN_STUDIO_ROUTES` (includes the compact embedded sub-navigation bar and toast stack) or `SHOKUNIN_STUDIO_CHILD_ROUTES` (if your host renders the five links directly in its own sidebar):

```ts
import { provideIcons } from '@ng-icons/core';
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import {
  HttpStudioBackend,
  SHOKUNIN_STUDIO_ICONS,
  SHOKUNIN_STUDIO_ROUTES,
  provideShokuninStudio,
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
      provideIcons(SHOKUNIN_STUDIO_ICONS),
    ],
    loadChildren: () =>
      import('@satish-krishna/shokunin-studio').then((m) => m.SHOKUNIN_STUDIO_ROUTES),
  },
];
```

## Integration Patterns

- **Backend topologies**: Shokunin does not need to be hosted remotely. Point `createShokuninClient` at an in-process ASP.NET Core host (`ConfigureForEmbeddedApp(routePrefix: "shokunin")` with `baseUrl: '/shokunin'`), a desktop loopback sidecar (`127.0.0.1` + `Shokunin.Auth.LocalToken`), a remote JWT/OIDC host, or pass a custom `StudioBackend` implementation (e.g. Tauri IPC).
- **Route embedding**: Use `SHOKUNIN_STUDIO_ROUTES` for the built-in compact `StudioShell` sub-navigation and fallback toast stack, or `SHOKUNIN_STUDIO_CHILD_ROUTES` if your host renders the five Studio links directly in its own sidebar.
- **Component embedding**: Import `SkStatechartFlow`, `SkWorkflowFlow`, `SkMonacoEditor`, `SkMonacoDiff`, `validateStatechart`, `validateWorkflow`, or `simulateStatechartEvent` directly to embed canvases or diagnostics inside custom host pages.
- **Reactive host context**: `provideShokuninStudio` accepts static values or Angular `Signal`s for `mode`, `backend`, `scopes`, and `navigation` (defaults to **Runtime**: `entities`, `runs`; **Authoring**: `statecharts`, `workflows`; `settings`, overridable by Dojo), plus `host` callbacks (`navigate`, `notify`, `onEntitySelected`, `onDefinitionPublished`, `onRunLaunched`).
- **Full-height layout & Monaco workers**: Give the host `<router-outlet />` container `display: flex; flex-direction: column; flex: 1 1 0%; min-height: 0; height: 100%; overflow: hidden` so Studio fills available vertical height without outer scrollbars while Monaco scrolls internally. Bundled `fesm2022/editor.worker.js` and `fesm2022/json.worker.js` resolve automatically under Angular esbuild, and any pre-existing `globalThis.MonacoEnvironment` is preserved.
