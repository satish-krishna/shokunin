```jsonc
{
  "repo": "tools",
  "system": "shokunin",
  "source_commit": "67eadc62c01d329f59b7a9996890a5392669adf0",
  "built": "2026-11-28",
  "built_by": "SatishKrishna Pilla"
}
```

# Context: tools

The tools stop mistakes before they reach a running service. A set of compile-time rules (SK0001 to SK0009) fails the build when an endpoint is unversioned, unprotected or bypasses the shared error handling, when code crosses a layer or module boundary it must not cross, or when a database is allowed to invent record ids. A code-generation pipeline captures the service's public HTTP contract in a committed file and a generated TypeScript client, so the contract cannot change without the change showing in review. A Keycloak script and its committed export define the sign-in setup (clients, permissions, a test user) used by the dev loop and the integration tests. The people relying on this are the engineers building the service, the reviewers who can trust these rules instead of checking them by eye, and CI.

## Domain terms

| Term | Meaning in this business |
|---|---|
| Analyzer rule (SK000x) | A rule that runs inside the compiler; every violation is a build error. |
| Endpoint | One HTTP operation of the service, such as reading an entity. |
| Shared result base | The one base every endpoint must build on; it is where a business failure becomes an HTTP status. |
| Scope / policy | A named permission an endpoint requires; six exist and each name doubles as its policy name. |
| Anonymous declaration | An explicit "no sign-in needed" marker on an endpoint. |
| Module | A self-contained feature area of the service (Workflows, Definitions, Entities). |
| Contracts surface | A module's narrow public face; other modules may use only this. |
| Layer | A tier inside a module: Domain, Application, Transport, Infrastructure. |
| Layer map | The committed text file listing which layer may not depend on which. Changing it is treated as changing a law. |
| Domain-minted identity | The business code creates a record's id before saving; the database never assigns it. |
| Contract drift | A difference between the committed API description or client and what the running service actually exposes. |
| Realm | The Keycloak configuration for this product: its clients, scopes, test user and organization. |
| Audience | A value stamped into tokens so the service accepts only tokens meant for it (`shokunin-api`). |

## What users can do today

- **Service developer:** gets immediate build errors for the violations below; regenerates the API description and client (`bun run codegen`, with the dev database running); starts the dev sign-in server and gets a token for the test person or the service client with any scopes they ask for.
- **Reviewer:** can rely on the structural rules below, which cannot be switched off, and still judges what they do not cover: whether an endpoint asks for the right scope, where caller identity is read from, and wire versus domain types.
- **CI:** builds everything (which runs the rules), runs the tests including the rules' own tests, regenerates the contract and fails on any drift, lints commit messages, skips heavy jobs for documentation-only changes, and runs quarantined flaky tests in a job that never blocks a merge.
- **Operator setting up a dev realm:** gets the committed realm imported on every dev start; changes it by running the setup script against a fresh Keycloak and committing the new export.

## Rules the system enforces

Each rule carries one provenance tag: `seen in code`, `confirmed by engineer`, or `intent unknown`.

| # | Rule | Provenance | Note |
|---|---|---|---|
| C1 | **SK0001:** every concrete endpoint in a service module must build on the shared result base. Abstract bases are exempt. | seen in code | EndpointContractAnalyzer.cs:113-135 |
| C2 | **SK0002:** a module with endpoints whose shared result base cannot be found fails the build, so SK0001 can never pass by checking nothing. | seen in code | EndpointContractAnalyzer.cs:101-111 |
| C3 | **SK0003:** every endpoint route must be a literal starting `/v<number>/`; a computed route fails too. Not seen: route-group prefixes, bases compiled in another assembly, and attribute-style routes. | seen in code | EndpointContractAnalyzer.cs:175-262; ADR-0027 |
| C4 | **SK0004:** Domain may not use Application, Transport or Infrastructure; Application may not use Transport or Infrastructure; Transport may not use Infrastructure. Layers are recognized by namespace in any first-party code. A `using` that never names a type is not caught. | seen in code | ArchLayers.txt:17-22; LayerDependencyAnalyzer.cs. ADR-0028 says "same assembly"; the code's wider reach is commented as deliberate. |
| C5 | **SK0005:** a missing or empty layer map fails the build, so the rules cannot vanish silently. | seen in code | LayerDependencyAnalyzer.cs:70-77 |
| C6 | **SK0006:** each malformed line in the layer map fails the build on its own; the well-formed lines keep enforcing. | seen in code | LayerRule.cs |
| C7 | **SK0007:** letting the database assign ids fails the build (identity columns, serial columns, hi-lo, generated-on-add values, or a Mongo object-id member). Not caught: raw SQL defaults, triggers, custom value generators, an omitted Mongo id, and attribute-style generation. | seen in code | DomainMintedIdentityAnalyzer.cs; ADR-0030 |
| C8 | **SK0008:** a module may use another module only through that module's contracts surface. Everything under one module name, provider adapters included, counts as that module. Host, shared kernel, web and engine are out of scope. An unused project reference is not caught. | seen in code | CrossModuleReferenceAnalyzer.cs; ADR-0031 |
| C9 | **SK0009:** every concrete endpoint must declare its required permissions or explicitly allow anonymous access, somewhere in its own type or an inherited setup. The rule proves a declaration exists, not that the scope is right. It passes on a name match alone when the endpoint framework cannot be resolved. | seen in code | EndpointAuthorizationAnalyzer.cs |
| C10 | None of the nine rules can be suppressed or downgraded: configuration files, warning lists and pragmas have no effect. The only way out is to edit the layer map or the rule code, and both are reviewed. | seen in code | every rule descriptor is marked not configurable, with severity error |
| C11 | The rules are attached to every project under the service and the engine, and each attachment also supplies the layer map. Test projects are not covered. | seen in code | service/src and engine/src Directory.Build.props; ADR-0027 |
| C12 | Code generation builds and boots the real service in development mode on port 5199, fetches its API description, writes it to the committed contract file, and regenerates the TypeScript client from it. It gives up after 60 seconds. | seen in code | dump-spec.ts; openapi-codegen.config.ts |
| C13 | CI regenerates the contract and the client and fails the pull request on any difference from what was committed, except for documentation-only changes. | seen in code | .github/workflows/ci.yml (codegen-drift) |
| C14 | The realm has a public client for people (interactive sign-in, redirect to `http://localhost:5000/*`) and a confidential client for services (client-credentials only, fixed secret). | seen in code | setup-realm.sh:17-25 |
| C15 | The realm's six scopes match the service's six permission names exactly and are optional for both clients, so a caller must ask for each by name and either client may ask for any. Restricting who may hold which scope is owed in a later slice. | confirmed by engineer | setup-realm.sh:37-44; Scopes.cs |
| C16 | Every token both clients mint carries the audience `shokunin-api`, which the dev service expects. The deployed settings leave the authority and audience blank, so the service refuses to start until they are set. | seen in code | setup-realm.sh:57-68; HostComposition.cs:120-144 |
| C17 | Token and session lifetimes are Keycloak's defaults (access token 5 minutes, session idle 30 minutes, session maximum 10 hours), and brute-force protection is off. Nothing in the setup script chooses them. | intent unknown | shokunin-realm.json |
| C18 | The realm holds a test user `pm` with password `pm` (the minimum username length is relaxed to allow it) and an organization `acme`. | seen in code | setup-realm.sh:72-87 |

## Systems and integrations

- **Compiler:** the rules run in every build of the service and engine, with their own test suite.
- **Running service and Postgres:** code generation boots the real service, which needs a reachable database.
- **Keycloak:** the dev sign-in server imports the committed realm on each start; the integration tests import the same file into their own container.
- **GitHub Actions:** runs the build, tests, contract drift check, commit lint and the quarantined-test job.

## Known oddities

- The tools README is out of date: it says the rules cover only the service, lists six rules instead of nine, gives an old test count, and mentions a database setup call that has since been removed. The code-generation script's comments repeat the last point. `seen in code`
- The scope list exists twice, once in the service and once in the realm, and nothing checks they agree. A mismatch would show only as a failing test or a refused token request. `seen in code`
- The realm enables organizations and an `organization` scope, but the service reads no tenant information yet. `intent unknown`
- The committed realm carries fixed credentials (the service client's secret and the `pm` user). It is a dev and test realm. `seen in code`
- The generated client's default address is the code-generation machine's own port (5199), so every consumer must override it. `seen in code`
- The API description marks every operation as needing a token but does not say which scope, so a client cannot tell from it what permission a call needs. `seen in code`
- Every project that runs the rules must be given the layer map, or SK0005 fails it. The two build-properties files are the only thing preventing that. `seen in code`
- The realm setup script hard-codes the dev container's name, must run from the repository root, and restarts Keycloak to export. `seen in code`
- The liveness check is registered outside the endpoint framework, so SK0009 never sees its anonymous declaration. `seen in code`
