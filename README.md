# Shokunin

A domain-agnostic, schema-driven orchestration engine and authoring Studio built on Workflow-Core: JSON workflow definitions with typed `SchemaStep<TInput, TOutput>` contracts and JSONPath/JMESPath binding, durable SCXML/XState-style statechart entities, parent/child entity hierarchies with bottom-up `child.changed` rollup propagation, headless and HTTP discovery, pluggable persistence (PostgreSQL, MongoDB, FileSystem, in-memory), and an Angular 22 Studio UI.

![Shokunin Studio Entity Inspector showing a parent/child entity hierarchy](docs/images/studio-entities-hierarchy.png)

## Guided Authoring Walkthrough (2 min)

Watch the narrated end-to-end **Define → Dry-Run → Publish → Run** walkthrough in Shokunin Studio (1080p MP4 with voiceover and English captions):

[![Watch the Shokunin Studio guided walkthrough (2:00, with voiceover)](docs/media/shokunin-demo-poster.png)](docs/media/shokunin.mp4)

> [▶ Watch `docs/media/shokunin.mp4`](https://github.com/user-attachments/assets/23a960ba-c112-42c6-b4d7-877c5379c8b7) — covers creating an unpublished workflow draft from a blueprint, adding steps from Discovery, publishing & launching a live run, dry-running an Expense Approval statechart lifecycle, and advancing a schema-driven entity with a full transition audit log.

## Architecture & Domain Agnosticism

The Shokunin engine libraries (`engine/src/`), modular service packages (`service/src/`), TypeScript client (`clients/typescript/`), and packaged Studio UI library (`@satish-krishna/shokunin-studio`) ship completely **bare bones** with zero hardcoded domain models. You author your own statechart and workflow definitions and register your own steps via `shokunin.AddStep<TStep>(logicalName)`.

To try a complete three-level **Application → Module → Feature / Bug** hierarchy model against any running Shokunin host, use the turnkey setup pack in [`examples/hierarchy/`](examples/hierarchy/README.md):

```bash
./examples/hierarchy/setup.sh http://127.0.0.1:5055
```

## Running the Deployable Service (Dev)

`.NET 10, SDK 10.0.102` (pinned in `global.json`). The reference host (`service/src/Shokunin.Host`) supports PostgreSQL (default), MongoDB, or FileSystem persistence:

1. **PostgreSQL + Keycloak (default dev stack)**: Start both containers with `docker compose up -d` (repo root `docker-compose.yml` — `postgres:16-alpine` on `5432` and `quay.io/keycloak/keycloak:26.4` on `8080` importing the `shokunin` realm). `service/src/Shokunin.Host/appsettings.Development.json` already points at them.
2. Run the host: `dotnet run --project service/src/Shokunin.Host` — the `Development` environment is picked up automatically.
3. Optional: seed the hierarchy example with `./examples/hierarchy/setup.sh http://127.0.0.1:5055` (pass `SHOKUNIN_TOKEN` when auth is enabled).
4. Tear down: `docker compose down -v` when done.

For zero-container local desktop or loopback sidecar runs, switch to FileSystem persistence + `LocalToken` auth (see [`docs/persistence-stores.md`](docs/persistence-stores.md) and [`docs/hosting-shokunin.md`](docs/hosting-shokunin.md)).

## Running Shokunin Studio UI (Standalone)

Run the following from `ui/` to explore Studio locally against the standalone opt-in **Interactive Demo Store** (pre-loaded with the Application → Module → Feature / Bug hierarchy) or connect to a live Shokunin host in Settings:

```bash
cd ui
npm ci
npm start
```

## Documentation Map

- **Consuming Shokunin (end-to-end host + Studio patterns for Dojo): [`docs/consuming-shokunin.md`](docs/consuming-shokunin.md)** — side-by-side backend + frontend recipes (in-process ASP.NET Core + embedded Angular Studio, separate microservice, desktop loopback sidecar, self-hosted SPA, headless engine & embedded visual primitives), theming/branding, and custom Guided templates.
- **Parent/child entity hierarchies: [`docs/entity-hierarchies.md`](docs/entity-hierarchies.md)** — `parentId`, `children.*` JMESPath rollups, bottom-up `child.changed` propagation, crash reconciliation, provider indexing, and HTTP/TypeScript usage.
- **Turnkey hierarchy example pack: [`examples/hierarchy/README.md`](examples/hierarchy/README.md)** — ready-to-publish statecharts, `entities.json`, `commands.json`, and `setup.sh` for the Application → Module → Feature / Bug model.
- **Hosting Shokunin in external web and desktop apps: [`docs/hosting-shokunin.md`](docs/hosting-shokunin.md)** — choosing a persistence bundle and auth provider, embedding inside an existing ASP.NET Core app, running a desktop loopback sidecar or headless in-process host, and consuming `@satish-krishna/shokunin-client`.
- **Shokunin Studio UI & library integration: [`docs/studio-integration.md`](docs/studio-integration.md)** — running Studio standalone, embedding the bare-bones `@satish-krishna/shokunin-studio` Angular 22 library, or serving Studio from `Shokunin.Studio.AspNetCore`.
- **Persistence stores & configuration: [`docs/persistence-stores.md`](docs/persistence-stores.md)** — PostgreSQL, MongoDB, FileSystem (with zero-scan in-memory parent index), in-memory test doubles, and the one-store-per-instance rule (ADR-0021).
- **Authoring external steps: [`docs/authoring-steps.md`](docs/authoring-steps.md)** — consuming `Shokunin.Workflows` from GitHub Packages and authoring `SchemaStep<TInput, TOutput>` implementations with mandatory `IStepMetadata`.
- **Workflow & statechart JSON format: [`docs/format.md`](docs/format.md)** — schema-driven v1 workflow format, load-time validation rules, and expression model.
- **TypeScript HTTP client: [`clients/typescript/README.md`](clients/typescript/README.md)** — installing and using `@satish-krishna/shokunin-client`.
- **Local container & Keycloak reference: [`docs/local-development.md`](docs/local-development.md)** — connection details, clients, scopes, test principals, minting tokens, and troubleshooting.
- **System constraints & ADRs: [`docs/system-constraints.md`](docs/system-constraints.md)** and [`docs/adr/`](docs/adr/0000-record-architecture-decisions.md).

## Building & Testing

Tests do not require `docker compose up` — the integration suite stands up ephemeral Testcontainers Postgres, Mongo, and Keycloak per run. Build and test with:

```bash
dotnet test Shokunin.sln -maxcpucount:1
```

The `-maxcpucount:1` flag is required for solution-wide runs (see `CLAUDE.md` and `docs/system-constraints.md`). Set `SHOKUNIN_TEST_TIMEOUT_SCALE=3` to reproduce CI's widened durable-test deadlines locally.

Commits follow Conventional Commits and are linted by CI on every pull request. Enable the same check locally, once per clone, with `git config core.hooksPath .githooks`.

## License

Shokunin is licensed under the [MIT License](LICENSE).
