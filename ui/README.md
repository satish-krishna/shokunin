# Shokunin Studio

Shokunin Studio is the Angular 22 authoring and operations UI for Shokunin, scaffolded on `satish-krishna/angular-jig` (SpartanNG Helm primitives, Zod + Angular Signal Forms, MVVM ViewModels, and mechanically enforced lint/wiring/contrast gates). It runs both as a **standalone web application** (`ui/`) and as a bare-bones **embeddable Angular library** (`@satish-krishna/shokunin-studio`).

![Shokunin Studio Entity Inspector showing the Application -> Module -> Feature/Bug hierarchy](../docs/images/studio-entities-hierarchy.png)

## Capabilities

- **Entity Inspector (`/entities`)**: Entity list/filter with parent/child tree indicators, **schema-driven Entity creation form** auto-generated from the chosen statechart's `dataSchema` (with Auto-ID and Advanced JSON toggle), clickable `Parent: <id>` navigation, live `Direct Children` rollup (`GET /v1/entities/{id}/children/summary`), pinned-version read-only `@foblex/flow` statechart overlay, business-friendly **Send Action** command dispatch (with Advanced/Idempotency toggle), and chronological transition audit trail.
- **Statechart Studio (`/statecharts`)**: **Guided 5-step Lifecycle Wizard** (default mode) with full-width live diagram preview, plain-English multi-condition & hierarchy rules, SLA timers, schema-driven Dry-Run simulator, and `localStorage` unpublished drafts + **Approve & Publish**; seamless switching to Visual (`@foblex/flow`), Split, Raw (`monaco-editor`), and Diff modes with lossless round-trip preservation and `C16`/`C17`/`C22`/`C32` engine-parity validation.
- **Workflow Studio (`/workflows`)**: **Guided 4-step Automation Wizard** (default mode) backed by `/v1/discovery/steps`, plain-English failure presets, discovered enum outcome routing, and `localStorage` unpublished drafts + **Approve & Publish**; seamless switching to Visual (`@foblex/flow` DAG & nested `fGroup` containers), Split, Raw, and Diff modes with `C1`–`C13` diagnostics.
- **Workflow Runs & Command Receipts (`/runs`)**: Workflow instance status table and ad-hoc launch, instance/command lookup (`GET /v1/instances/{id}` and `GET /v1/commands/{id}`), live Monaco JSON payload/result viewer, and interactive demo activity route-back controls (visible only when a demo backend is active).
- **Studio Settings (`/settings`)**: Light/Dark/System theme selector (syncing automatically with host `.dark` class or `provideShokuninStudio({ isDark })` when embedded in Dojo), Standalone vs Dojo Embedded preview toggle, and live Shokunin host connection configuration via `@satish-krishna/shokunin-client`.

![Shokunin Studio Runs & Receipts showing an active CI workflow run linked to feat-sso](../docs/images/studio-runs.png)

## Local Development (Standalone)

Run the following commands from `ui/`:

```bash
npm ci
npm run build:client
npm start
```

When running standalone `npm start` without an injected `window.__SHOKUNIN_STUDIO_CONFIG__.apiBaseUrl`, [`app.config.ts`](src/app/app.config.ts) wires the separate [`DemoStudioBackend`](src/demo/demo-studio-backend.ts) pre-loaded with the **Application → Module → Feature / Bug** hierarchy example so every screen works immediately without a backend. Open **Settings** to connect to any live Shokunin host URL and optional bearer token (or seed a live host using [`examples/hierarchy/setup.sh`](../examples/hierarchy/setup.sh)).

## Embedding as a Bare-Bones Library (`@satish-krishna/shokunin-studio`)

The packaged library (`npm run build:lib` -> `ui/dist/shokunin-studio-pkg`) excludes `src/demo/` completely and defaults to `HttpStudioBackend` with zero seeded domain models. Install `@satish-krishna/shokunin-studio` from GitHub Packages (published automatically alongside the NuGet packages and `@satish-krishna/shokunin-client` by `.github/workflows/publish-packages.yml`).

Add the Flow, Monaco, and Studio styles to your host's `angular.json` (`styles`), add `@source "../node_modules/@satish-krishna/shokunin-studio";` to your host `src/styles.css`, and mount `SHOKUNIN_STUDIO_ROUTES`:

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
          createShokuninClient({ baseUrl: '/shokunin', getAccessToken: () => auth.token() }),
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

In `embedded` mode `SHOKUNIN_STUDIO_ROUTES` renders `StudioShell` (relative links for `entities`, `runs`, `statecharts`, `workflows`, `settings`, backend status badge, and full-height router outlet) while omitting the standalone sidebar/topbar chrome. If your host renders those links directly in its own sidebar, mount `SHOKUNIN_STUDIO_CHILD_ROUTES` instead, or import `SkStatechartFlow`, `SkWorkflowFlow`, `SkMonacoEditor`, and validators directly.

For the full topology matrix, reactive `Signal` host context contract, callbacks, theme token inheritance, and Monaco worker details, see [`docs/studio-integration.md`](../docs/studio-integration.md).

## Verification Commands

```bash
npm run lint              # ESLint (angular-jig constitution) + App-CSS gate + Stylelint
npm run check:wiring      # Verify every public ViewModel and component member is wired
npm run count             # Confirm 0 angular-jig primitive/icon/style violations
npm run check:contrast    # Verify WCAG AA contrast ratios for all theme token pairs
npm test                  # Run Vitest unit & wiring tests
npm run build             # Build @satish-krishna/shokunin-client + standalone Angular app
npm run build:lib         # Build @satish-krishna/shokunin-studio APF library (verifies zero demo leaks)
npm run check:boot        # Playwright boot check across all 5 routes (requires Chromium)
npm run check:interaction # Playwright overlay interaction check across routes
```
