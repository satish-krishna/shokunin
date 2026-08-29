# Local development containers

The repository's `docker-compose.yml` runs the two backing services the deployable host needs for a `dotnet run` loop: **Postgres**, which holds every byte of persisted state, and **Keycloak**, which issues the tokens the host validates.

Neither container is used by the test suite. The integration tests stand up their own ephemeral Postgres and their own Keycloak through Testcontainers, so `dotnet test` is hermetic and passes on a machine that has never run `docker compose up`. Compose exists for the developer loop and for regenerating the OpenAPI dump; the suite exists independently of it. That separation is deliberate — a suite that depended on a hand-managed container would go green or red based on what was left running from yesterday.

```mermaid
flowchart LR
  subgraph compose["docker compose (dev loop)"]
    PG[("postgres:16-alpine :5432")]
    KC["keycloak:26.4 :8080"]
  end
  Host["Shokunin.Host (dotnet run)"]
  Host -->|"Workflows:ConnectionString"| PG
  Host -->|"Security:Authority — JWKS and issuer discovery"| KC

  subgraph tests["dotnet test (hermetic)"]
    TPG[("Testcontainers postgres")]
    TKC["Testcontainers keycloak"]
  end
  Suite["Shokunin.IntegrationTests"] --> TPG
  Suite --> TKC
```

## Getting started

```bash
docker compose up -d
dotnet run --project service/src/Shokunin.Host
```

`dotnet run` defaults to the `Development` environment, so `service/src/Shokunin.Host/appsettings.Development.json` is picked up automatically. It already points `Workflows:ConnectionString` at the compose Postgres and `Security:Authority` at the compose Keycloak realm, so no environment variables are needed for the normal loop.

`docker compose down` stops both containers and keeps the Postgres volume. `docker compose down -v` drops it, which resets the database to empty and, because Keycloak runs on an embedded database, resets the realm too — see "Realm state is disposable" below.

## Postgres

| | |
|---|---|
| Image | `postgres:16-alpine` |
| Port | `5432` |
| Database / user / password | `shokunin` / `postgres` / `postgres` |
| Volume | `shokunin-postgres-data` (named, survives `docker compose down`) |

The host selects Postgres explicitly at its composition root and there is no runtime provider switch (ADR-0021, ADR-0032). `Program.cs` reads `Workflows:ConnectionString` **eagerly, before `builder.Build()`**, and throws without it — which is why anything that boots the real host, including the OpenAPI spec dump behind `bun run codegen`, needs this container up first.

Schema is not created by the compose container and not by `EnsureCreated()`. Each provider assembly owns its own schema and applies it at boot through `ISchemaInitializer`, which the host resolves after `builder.Build()` and ahead of every `IHostedService`, inside one Postgres advisory-lock lease (ADR-0029). A fresh volume therefore migrates itself on the first `dotnet run`; there is no separate setup step.

The same Postgres is also the lock substrate. Advisory locks back both workflow-core's host lock and the statechart per-entity lock, and those two use **separate connections on purpose** — an advisory lock is session-scoped, so a long-held entity lock sharing a connection with poll-rate host-lock churn was the mechanism behind issue #26. The reasoning lives in `PostgresLockingRegistration`; nothing about it needs configuring here.

## Keycloak

| | |
|---|---|
| Image | `quay.io/keycloak/keycloak:26.4` |
| Port | `8080` |
| Mode | `start-dev --import-realm`, embedded database |
| Admin console | <http://localhost:8080> — `admin` / `admin` |
| Realm | `shokunin`, imported from `tools/keycloak/shokunin-realm.json` on every start |
| Issuer | `http://localhost:8080/realms/shokunin` |
| Audience | `shokunin-api` |

The host requires both `Security:Authority` and `Security:Audience`, and throws at startup when either is missing or blank. Booting with authentication quietly disabled is precisely the failure the guard exists to prevent, so there is no fallback and no "development mode" bypass.

**`Security:Audience` must never default to `account`.** Keycloak puts `account` in the `aud` of essentially every token any client on any realm mints, so validating against it accepts a token minted for a completely different client — it validates nothing while looking like it validates something. The realm therefore carries a dedicated `shokunin-api` client scope with an `oidc-audience-mapper`, attached as a *default* scope on both clients so the claim lands on every access token regardless of which other scopes were requested.

### Three container facts established by running it

Each of these was a plausible thing to get wrong, so they are recorded rather than rediscovered:

- The feature flag is `KC_FEATURES: organization`, **singular**. `organizations` is rejected and the container exits with code 2.
- Keycloak 26 renamed the bootstrap admin variables to `KC_BOOTSTRAP_ADMIN_USERNAME` / `KC_BOOTSTRAP_ADMIN_PASSWORD`. The older `KEYCLOAK_ADMIN` pair is ignored.
- `--import-realm` against an empty directory is fine. It logs the import and carries on, so the compose file is valid before any realm file exists.

### Principals

The realm ships one client per principal kind, which is the shape `ICurrentUser.Actor` has documented since Slice 0.

| Client | Kind | Flow | Credentials | `Actor` |
|---|---|---|---|---|
| `shokunin-ui` | Human | Authorization code; direct grant also enabled | Public client; test user `pm` / `pm` | `user:{sub}` |
| `shokunin-svc` | Service | Client credentials | Secret `shokunin-svc-secret` | `svc:{client_id}` |

Direct-access grants are enabled on the UI client so a token can be minted without a browser round trip. That is a convenience for tests and for `curl`; it is not how a real interactive caller is expected to authenticate.

Principal kind carries **no authorization logic**. A service is simply a principal holding different scopes, so there is one code path rather than two. The kind survives in `Actor` for audit, where it is useful and harmless.

`JwtCurrentUser` distinguishes the two by looking for the `client_id` claim first. Two near-misses are worth knowing about: `azp` is present on *both* token kinds and so cannot separate them, and Keycloak names a service account's `preferred_username` as `service-account-{clientId}`, which is a string that merely looks like a username.

### Scopes

Six scopes, verbs over resource classes, each one also the name of the authorization policy registered for it — so an endpoint's `Policies(...)` argument and the token's scope string are the same value and cannot drift apart. The list lives in `Shokunin.SharedKernel.Scopes`.

`definitions:read`, `definitions:publish`, `entities:read`, `entities:write`, `commands:submit`, `commands:read`

Every scope exists as an **optional** client scope on both clients. Optional rather than default, because a real caller should ask for what it needs by name. Keycloak rejects a scope that is not a client scope of the realm with `invalid_scope`, so a new scope means a realm change, not just a new constant.

Default deny sits underneath all of it: an endpoint that declares neither `Policies(...)` nor `AllowAnonymous()` fails the build under analyzer rule `SK0009`, and a request without a valid token is rejected at the pipeline before it reaches an endpoint at all.

### Getting a token by hand

```bash
# Service principal
curl -s -X POST http://localhost:8080/realms/shokunin/protocol/openid-connect/token \
  -d grant_type=client_credentials \
  -d client_id=shokunin-svc -d client_secret=shokunin-svc-secret \
  -d scope="entities:read entities:write"

# Human principal
curl -s -X POST http://localhost:8080/realms/shokunin/protocol/openid-connect/token \
  -d grant_type=password -d client_id=shokunin-ui \
  -d username=pm -d password=pm \
  -d scope="definitions:read"
```

Omit the `scope` field entirely when no particular scope is wanted. Keycloak rejects an empty `scope` value with `invalid_scope`, so a plain authenticated token is the *absence* of the field rather than a blank one.

```mermaid
sequenceDiagram
  participant C as Caller
  participant K as Keycloak (:8080)
  participant H as Shokunin.Host
  C->>K: POST /token (grant plus requested scopes)
  K-->>C: access_token (iss, aud=shokunin-api, scope, azp, client_id?)
  C->>H: request with Authorization Bearer header
  H->>K: JWKS and discovery (cached)
  H->>H: validate issuer and audience, else 401
  H->>H: check the route's scope policy, else 403
  H->>H: JwtCurrentUser maps claims onto ICurrentUser
  H-->>C: response
```

401 and 403 stay distinct, and the distinction is asserted rather than assumed. Collapsing them makes a permissions bug look like a login bug.

### Realm state is disposable

Keycloak runs in dev mode on its embedded database, so realm state does not survive `docker compose down -v`. That is why the realm is a **file** imported on every start rather than console configuration someone remembers to redo.

`tools/keycloak/shokunin-realm.json` is a committed export and the single source of truth. Both the compose container and the Testcontainers fixture import that same file, so the dev loop and the test suite authenticate against identical realm configuration.

To change the realm, edit `tools/keycloak/setup-realm.sh` and re-run it against a **fresh** Keycloak; it configures the realm through `kcadm` and then exports over the committed JSON. Editing the 85KB export by hand is not the workflow — the script is the readable form, and it carries the reasoning for each non-obvious step in comments.

```bash
docker compose down -v && docker compose up -d
# wait for Keycloak to report ready, then
./tools/keycloak/setup-realm.sh
git diff tools/keycloak/shokunin-realm.json
```

Two of the script's steps look strange and are not:

- It relaxes the realm's declarative user-profile minimum username length from 3 to 1, because the fixture user is named `pm`. Without it, user creation fails with `error-invalid-length`.
- It exports by stopping the container, committing its filesystem, and running `kc.sh export` inside a throwaway container built from that snapshot. `kc.sh export` cannot run via `docker exec` while the server is up: dev mode's embedded H2 database file-locks against the running JVM and the export fails with "The file is locked".

The realm also carries an organization named `acme`. Nothing consumes it yet — Slice 5A is authentication only. It exists so that the tenancy slice inherits a proven fixture rather than rebuilding one.

## Troubleshooting

| Symptom | Cause |
|---|---|
| Host throws at startup naming `Workflows:ConnectionString` | Postgres is not up, or the environment is not `Development`. `Program.cs` reads it before `builder.Build()`. |
| Host throws naming `Security:Authority` or `Security:Audience` | Same eager-configuration path. The guard is deliberate; do not blank the key to get past it. |
| Keycloak container exits with code 2 | `KC_FEATURES` is plural. It is `organization`. |
| `invalid_scope` from the token endpoint | The scope is not registered on the realm, or an empty `scope` field was sent. |
| `invalid_grant`, "Account is not fully set up" | The user is missing `email`, `firstName` or `lastName`, all three required by the realm's user profile. |
| `bun run codegen` fails to boot the host | Postgres is not up. The spec dump boots the real application. |
| Tokens validate against the wrong client | `Security:Audience` has drifted to `account`. It must be `shokunin-api`. |

## See also

- `docs/adr/0021-persistence-provider-adapters-one-store.md` and `docs/adr/0032-statechart-runtime-hosting.md` — why the provider is a composition-root choice with no runtime switch.
- `docs/adr/0029-provider-owned-schema.md` — `ISchemaInitializer`, and why `EnsureCreated()` is gone.
- `docs/adr/0027-request-pipeline.md` — the endpoint contract, and `SK0009`'s default-deny rule.
- `docs/superpowers/specs/2026-08-27-auth-slice-5-design.md` — the authentication and tenancy design these containers serve.
- `NOTES.md` — the host wiring contract.
