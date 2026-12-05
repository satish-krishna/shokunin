# Shokunin

A schema-driven orchestration engine built on Workflow-Core: JSON workflow data, user-defined steps with typed DTO contracts and JSONPath/JMESPath binding, and a custom JSON definition loader.

Design spec: `docs/format.md`

Foundation proven across four spikes (see the workflow-lock-spike and workflow-binding-spike repos).

## Running the deployable service (dev)

`.NET 10, SDK 10.0.102` (pinned in `global.json`). The deployable host (`service/src/Shokunin.Host`) needs two containers running to start: Postgres, because it selects that provider explicitly at its composition root (ADR-0021), and Keycloak, because it validates bearer tokens and refuses to boot with authentication unconfigured.

1. Start both: `docker compose up -d` (repo root `docker-compose.yml` — `postgres:16-alpine` on 5432 with a named volume, and `quay.io/keycloak/keycloak:26.4` on 8080 importing the `shokunin` realm). `service/src/Shokunin.Host/appsettings.Development.json` already points `Workflows:ConnectionString` and `Security:Authority`/`Security:Audience` at them.
2. Run the host: `dotnet run --project service/src/Shokunin.Host` (or `dotnet run` from that directory) — the `Development` environment is the default for `dotnet run`, so `appsettings.Development.json` is picked up automatically.
3. Tear down: `docker compose down -v` when done (drops the named volume too).

**Full container reference: [`docs/local-development.md`](docs/local-development.md)** — connection details, the realm's clients, scopes and test principals, how to mint a token by hand, how to change the realm, and a troubleshooting table.

**Persistence stores & configuration: [`docs/persistence-stores.md`](docs/persistence-stores.md)** — supported backends (PostgreSQL, MongoDB, FileSystem, in-memory), how the one-store-per-instance invariant works (ADR-0021), and the `IServiceCollection` registration methods.

**Authoring external steps: [`docs/authoring-steps.md`](docs/authoring-steps.md)** — consuming `Shokunin.Workflows` from the private GitHub Packages NuGet feed and authoring `SchemaStep<TInput, TOutput>` implementations.

**Hosting Shokunin in external web and desktop apps: [`docs/hosting-shokunin.md`](docs/hosting-shokunin.md)** — choosing a persistence bundle and auth provider, embedding inside an existing ASP.NET Core app, running a desktop loopback sidecar or headless in-process host, and consuming `@satish-krishna/shokunin-client`.

**Shokunin Studio UI & Dojo integration: [`docs/studio-integration.md`](docs/studio-integration.md)** — running Shokunin Studio (`ui/`) standalone or embedding `@satish-krishna/shokunin-studio` inside an Angular 22 host across in-process, loopback sidecar, and remote backend topologies.

Tests do not need step 1 — the integration suite stands up its own ephemeral Testcontainers Postgres and Keycloak per run, via `Workflows__ConnectionString` and `Security__*` env vars that override `appsettings.Development.json`. Build/test with `dotnet test Shokunin.sln -maxcpucount:1` — the flag is required, not optional (see `CLAUDE.md`).

Commits follow Conventional Commits and are linted by CI on every pull request. Enable the same check locally, once per clone, with `git config core.hooksPath .githooks` — it runs `commitlint` on the message you are writing and catches the common one, a body line over 100 characters.

Set `SHOKUNIN_TEST_TIMEOUT_SCALE=3` to reproduce a CI-only timeout locally. CI runs with that value because `Shokunin.Statecharts.Durable.Tests`' completion deadlines were tuned on a workstation and a 2-core runner is slower; the variable widens those waits and nothing else. See the timeout bullet in `CLAUDE.md` before changing any deadline in that project.
