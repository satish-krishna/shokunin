# Shokunin Studio

Shokunin Studio is the Angular 22 authoring and operations UI for Shokunin, scaffolded on `satish-krishna/angular-jig` (SpartanNG Helm primitives, Zod + Angular Signal Forms, MVVM ViewModels, and mechanically enforced lint/wiring/contrast gates). It runs both as a **standalone web application** and as an **embeddable Dojo module**.

## Capabilities

- **Statechart Builder (`/statecharts`)**: Visual graph editor powered by `@foblex/flow`, bidirectional Raw Mode and Diff Mode powered by `monaco-editor`, Discovery-driven JSON Schema autocomplete, real-time engine-parity validation (`C16`, `C17`, `C22`, `C32`, Discovery checks), and an interactive JMESPath guard simulator.
- **Workflow Builder (`/workflows`)**: Visual DAG and container builder powered by `@foblex/flow` (including nested `fGroup` containers for `foreach`, `if`, `while`, `parallel`, `recur`, and `schedule` plus multi-outcome routing ports), bidirectional Raw/Split/Diff Monaco editing, Discovery step palette, and `C1`–`C13` diagnostics.
- **Entity Inspector (`/entities`)**: Entity list/filter, creation form validated with Zod + Signal Forms, pinned-version read-only Foblex statechart overlay highlighting current and visited states, live command dispatch with idempotency key and `409 Conflict` arbitration, and chronological transition audit trail.
- **Workflow Runs & Command Receipts (`/runs`)**: Workflow instance status table and ad-hoc launch, instance/command lookup (`GET /v1/instances/{id}` and `GET /v1/commands/{id}`), live Monaco JSON payload/result viewer, and interactive demo activity route-back controls.
- **Studio Settings (`/settings`)**: Light/Dark/System theme selector, Standalone vs Dojo Embedded preview toggle, and Shokunin Host connection switching between the built-in Interactive Demo Store and a live Shokunin host via `@satish-krishna/shokunin-client`.

## Local Development (Standalone)

Run the following commands from `ui/`:

```bash
npm install
npm run build:client
npm start
```

By default Studio boots against the in-memory **Interactive Demo Store** so every screen works immediately without a running backend. Open **Settings** to connect to a live Shokunin host URL and optional bearer token.

## Embedding as a Dojo Module (`@satish-krishna/shokunin-studio`)

Build the Angular Package Format (APF) library locally with `npm run build:lib` (outputs to `ui/dist/shokunin-studio-pkg`), or install `@satish-krishna/shokunin-studio` from GitHub Packages (published automatically alongside the NuGet packages and `@satish-krishna/shokunin-client` by `.github/workflows/publish-packages.yml`).

Add the Flow, Monaco, and Studio styles to Dojo's `angular.json` (`styles`), add `@source "../node_modules/@satish-krishna/shokunin-studio";` to Dojo's `src/styles.css`, and mount `SHOKUNIN_STUDIO_ROUTES`:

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
          createShokuninClient({ baseUrl: '/shokunin', getAccessToken: () => auth.token() }),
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

In `embedded` mode `SHOKUNIN_STUDIO_ROUTES` renders `StudioShell` (relative links for `statecharts`, `workflows`, `entities`, `runs`, `settings`, backend status badge, and full-height router outlet) while omitting the standalone sidebar/topbar chrome. If Dojo renders those links directly in its own sidebar, mount `SHOKUNIN_STUDIO_CHILD_ROUTES` instead, or import `SkStatechartFlow`, `SkWorkflowFlow`, `SkMonacoEditor`, and validators directly.

Shokunin does not need to be hosted remotely: point `createShokuninClient` at an in-process ASP.NET Core mount (`baseUrl: '/shokunin'`), a desktop loopback sidecar (`http://127.0.0.1:<port>` + `LocalToken`), a remote JWT/OIDC host, or a custom `StudioBackend` adapter. Ensure the host container around `<router-outlet />` is a constrained full-height flex column (`min-height: 0; height: 100%; overflow: hidden`) so Studio fills the viewport with no outer scrollbars while Monaco scrolls internally.

For the full topology matrix, reactive `Signal` host context contract, callbacks, theme token inheritance, and Monaco worker details, see [`docs/studio-integration.md`](../docs/studio-integration.md).

## Verification Commands

```bash
npm run lint           # ESLint (angular-jig constitution) + App-CSS gate + Stylelint
npm run check:wiring   # Verify every public ViewModel and component member is wired
npm run count          # Confirm 0 angular-jig primitive/icon/style violations
npm run check:contrast # Verify WCAG AA contrast ratios for all theme token pairs
npm test               # Run Vitest unit & wiring tests
npm run build          # Build @satish-krishna/shokunin-client + standalone Angular app
npm run build:lib      # Build @satish-krishna/shokunin-studio Angular Package Format library
npm run check:boot     # Playwright boot check across all 5 routes (requires Chromium)
```
