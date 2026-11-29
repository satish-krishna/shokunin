```jsonc
{
  "repo": "service",
  "system": "shokunin",
  "source_commit": "87aed51effc068474fe5c93b3887835648f46eb7",
  "built": "2026-11-28",
  "built_by": "SatishKrishna Pilla"
}
```

# Context: service

The Shokunin service is the deployable back end that lets other software define, run and track long-lived business processes over a web API. Authors publish versioned process definitions to a catalog. Callers then create entities (one feature, one policy) that follow their pinned definition through states as commands are submitted against them, with every change recorded: current state, full transition history, and who caused each move. It relies on the engine for all orchestration and adds the HTTP surface, sign-in and permissions, the definition catalog, replay-safe command intake, and startup database management. Its users are the engineers who publish definitions, the client applications and automation that create entities and submit commands, and an eventual UI for people making manual decisions. Callers sign in through Keycloak, and every business operation requires one named permission.

## Domain terms

| Term | Meaning in this business |
|---|---|
| Definition | A named, versioned process description stored as text. Two kinds: a statechart (what entities run) and a workflow (a scripted sequence of steps). |
| Definition id | The caller-chosen name of a definition, such as `feature-statechart`, shared by all its versions. |
| Version | The catalog's own sequence number (1, 2, 3...) assigned each time a definition's content changes. Unrelated to any version number written inside the definition text. |
| Active / deprecated | A version's status. Deprecated versions are hidden from default lists and from "latest" but are never deleted and stay readable. |
| Publish | Submit definition text. It creates the next version, or confirms that identical content is already the latest. |
| Entity | One running instance of a statechart, with a caller-chosen id, a type, a current state, a status, a data record and a change counter. |
| Pinned definition | The exact definition version an entity was created against; it follows that text for its whole life. |
| Command | A request to apply one event (such as `prd.approved`) to one entity. Its caller-chosen id doubles as a replay-safe retry key, and its receipt can be read back later. |
| Command status | `pending`, `applied`, `dropped_unhandled` (the state has no rule for that event), `dropped_stale` (a deadline event arrived after the entity moved on), `error`. |
| Scope | A named permission in a sign-in token. Six exist: `definitions:read`, `definitions:publish`, `entities:read`, `entities:write`, `commands:submit`, `commands:read`. |
| Actor | Who did something, recorded as `user:<name>` for a person or `svc:<client>` for a service, always taken from the token. |
| Kata | An external command-line program that runs an AI-agent task and writes a verdict file. |
| Triage | The built-in sample workflow: it runs a kata, then records "would-escalate" for a `high` severity verdict and "would-remediate" otherwise. It only records a decision. |
| Cursor | An opaque "next page" token for lists, bound to the filters and sort it was issued under. |

## What users can do today

All business endpoints live under `/v1`. Any unmatched path also requires sign-in.

- **Anyone, no sign-in:** check liveness (`GET /health/live`) and browse the API documentation (`/openapi`, `/scalar`).
- **Definition publishers (`definitions:publish`):** publish a definition (`POST /v1/definitions`: 201 for a new version, 200 when identical to the latest) and deprecate a version (`DELETE /v1/definitions/{id}/versions/{version}`).
- **Definition readers (`definitions:read`):** list the latest version of each definition, filtered by kind, name fragment and deprecated status, sorted and paged (`GET /v1/definitions`); read the latest active version (`GET /v1/definitions/{id}`); read one exact version, even a deprecated one (`GET /v1/definitions/{id}/versions/{version}`).
- **Entity writers (`entities:write`):** create an entity against a definition, optionally naming a version (`POST /v1/entities`).
- **Entity readers (`entities:read`):** read one entity (`GET /v1/entities/{id}`), its transition history (`GET /v1/entities/{id}/transitions`), and list entities filtered by type, state and status (`GET /v1/entities`). The same scope currently reads raw workflow-run data (`GET /v1/instances/{id}`); see C4.
- **Command submitters (`commands:submit`):** send an event to an entity (`POST /v1/entities/{id}/commands`, always 202 with a receipt link).
- **Command readers (`commands:read`):** read a command receipt (`GET /v1/commands/{id}`).
- **Operators:** have no endpoints. They set the identity-provider address, the expected audience and the database connection, and optionally the kata program's location. The database is prepared automatically at startup. Nothing over HTTP starts a workflow or lists triage decisions.

## Rules the system enforces

Each rule carries one provenance tag: `seen in code`, `confirmed by engineer`, or `intent unknown`.

| # | Rule | Provenance | Note |
|---|---|---|---|
| C1 | Every request needs a valid sign-in token issued for this service, or it is refused as unauthenticated (401). Only the liveness check and the API documentation are exempt. | seen in code | HostComposition.cs:151-168; AuthenticationTests |
| C2 | A valid token without the permission an operation needs is refused as forbidden (403), distinct from unauthenticated. | seen in code | ScopeHandler; AuthorizationTests |
| C3 | Each business operation requires exactly one scope, as listed above, read from the token's space-separated scope list. People and services differ only in the scopes they hold; there are no roles. | seen in code | each endpoint's Configure(); EndpointAuthorizationGateTests |
| C4 | Reading a workflow run requires `entities:read`. The engineer confirmed this is a placeholder: a dedicated permission for workflow runs is owed. | confirmed by engineer | GetInstanceStatusEndpoint.cs:35 |
| C5 | Any signed-in client may request any of the six scopes, including the right to publish definitions; nothing ties a scope to a particular person or service. The engineer confirmed restricting this is owed in a later slice. | confirmed by engineer | setup-realm.sh:37-44; ScopeRequirement.cs:19 |
| C6 | The actor recorded for every change comes only from the token (`svc:<client>` or `user:<name>`). An actor claimed in a request body is ignored. | seen in code | JwtCurrentUser.cs; CommandIntakeActorAttributionTests |
| C7 | The service refuses to start without an identity-provider address or an expected token audience. The audience never falls back to a generic value that would accept tokens minted for other applications. | seen in code | HostComposition.cs:120-135; BootSmokeTests |
| C8 | Outside development, the identity provider must be reached over HTTPS. | seen in code | HostComposition.cs:144 |
| C9 | The service refuses to start without a database connection. It uses exactly one database technology per deployment, Postgres today, chosen in code with no runtime switch. | seen in code | Program.cs; ADR-0021, ADR-0032 |
| C10 | Before serving traffic, the service creates or updates its own database structures. One server at a time does this, waiting up to 30 seconds for a database-wide lock. It refuses to start rather than run on an outdated database. | seen in code | HostComposition.InitializeSchema; ADR-0029 |
| C11 | At startup the built-in triage workflow is published to the catalog and made runnable. A restart does not create a new version, because identical content is recognized. | seen in code | WorkflowsInitializer.StartAsync; SeededDefinitionTests |
| C12 | Definition, entity and command ids are required, at most 200 characters, and may not contain `/`. | seen in code | ResourceId.cs:16-31 |
| C13 | A definition must be non-empty text that the engine can actually load for its kind; otherwise publishing fails (400) with the engine's own message. Nothing unloadable enters the catalog. | seen in code | DefinitionPublisher.cs |
| C14 | The definition kind must be workflow or statechart, in any letter case; anything else is rejected (400). | seen in code | PublishDefinitionEndpoint.cs |
| C15 | Published content never changes. Any change becomes a new version, numbered from 1 per definition id. | seen in code | ADR-0031 |
| C16 | Publishing content identical to the latest active version creates nothing and returns that version (200). If the latest is deprecated, the same content becomes a new active version. | seen in code | PgDefinitionStore.Publish |
| C17 | Simultaneous publishes of the same definition retry up to 8 times; if still colliding, the caller gets a conflict (409) and may try again. | intent unknown | PgDefinitionStore.cs (PublishAttempts = 8); the figure is unexplained |
| C18 | Deprecating a version never deletes it. It leaves default lists and "latest", stays readable by exact version forever, and deprecating it again succeeds. An unknown version is not found (404). | seen in code | DeprecateDefinitionEndpoint |
| C19 | "Latest" means the newest active version. A definition whose versions are all deprecated reads as not found (404). | seen in code | IDefinitionStore.Latest |
| C20 | Definition lists show the newest version of each id, applying filters before choosing the newest. The name filter is a case-insensitive "contains" match with special characters taken literally. | seen in code | PgDefinitionStore.List; ADR-0034 |
| C21 | Both lists return 50 items by default and at most 200. A page size outside 1-200 is rejected (400), not trimmed. | seen in code | ListDefinitionsEndpoint; EntityLister |
| C22 | Lists sort only by creation time or id, ascending or descending: creation time defaults to newest first, id to A-Z. Unknown values, including bare numbers, are rejected (400). | seen in code | ListDefinitionsEndpoint; EntityLister |
| C23 | A page cursor works only with the filters, sort and order it was issued under; a tampered, malformed or foreign cursor is rejected (400). Changing the page size mid-walk is allowed. Definition paging can skip or repeat an id if a version is published mid-walk. | seen in code | Cursor.cs; ADR-0034 |
| C24 | Ids sort by raw byte order on every database, so paging agrees across Postgres and Mongo. | seen in code | ADR-0034 |
| C25 | An entity must be created against a definition that exists, and only a statechart can back one; a workflow definition is rejected (400). An unknown definition or version is not found (404). | seen in code | EntityCreator.cs |
| C26 | Without a version, a new entity pins the latest active version. With a version, no new entity may pin a deprecated one. The code currently allows it; the engineer called this a bug (ADR-0031 is the rule). | confirmed by engineer | EntityCreator.cs has no status check on an explicit version |
| C27 | A new entity's starting data must satisfy the definition's data schema (type-checked; extra fields allowed). A violation, or a definition whose initial state runs an activity, is rejected (400). | seen in code | EntityCreator; ADR-0020 |
| C28 | Creating an entity with an id that already exists is a conflict (409). | seen in code | EntityCreator; Rejects_a_duplicate_id_with_409 |
| C29 | A command needs a command id, an entity id and an event type, and its payload, if present, must be a JSON object; otherwise it is rejected (400). Event types have no length limit. | seen in code | CommandSubmitter.cs; SubmitCommandEndpoint.cs |
| C30 | Event types beginning with `activity.` are reserved for the system's own automation and are rejected (400). | seen in code | CommandSubmitter.cs |
| C31 | A command against an unknown entity is not found (404) and leaves no record. | seen in code | CommandSubmitter.Submit |
| C32 | A command is applied straight away and the caller always gets 202 with a receipt link, even when the change already committed, because follow-on work may still be running. A failure while applying also returns 202, with the receipt left pending, never a 500. | seen in code | SubmitCommandEndpoint; CommandSubmitter.DispatchAndResolve; ADR-0033 |
| C33 | Resubmitting a command id with the same content returns the stored result and applies nothing twice. Payload key order and whitespace don't matter. Reusing an id for different content is a conflict (409). | seen in code | CommandFingerprint.cs |
| C34 | Only one caller acts on a given command at a time; a concurrent duplicate sees the stored state instead of applying the event again. | seen in code | ICommandStore.TryClaim |
| C35 | A pending command is retried when resubmitted. If the entity has not moved since, the event is applied; if it has, the command closes as `error` rather than risk applying twice. A claim older than 90 seconds counts as abandoned. | seen in code | CommandSubmitter.Resume; ADR-0033. The 90 s assumes the engine's 30 s lock wait plus 30 s run limit. |
| C36 | An event the entity's current state does not handle changes nothing and is recorded as `dropped_unhandled`, not as an error. | seen in code | CommandSubmitter.StatusFor |
| C37 | Reading an unknown entity or its history is not found (404). An entity with no transitions has an empty history. Entity lists reject an unknown status (400). | seen in code | EntityReader; EntityLister |
| C38 | Errors map to statuses: invalid input 400, not found 404, conflict 409, anything unexpected 500. All errors share one format. An unexpected failure shows only a generic message and a correlation id. | seen in code | ResultEndpoint.cs; FallbackExceptionHandler.cs; ErrorContractTests |
| C39 | Triage records "would-escalate" only for a `high` severity verdict and "would-remediate" otherwise. A failed, timed-out or cancelled kata run, or no kata program configured, also records "would-remediate" with empty severity. The engineer called that unintended: a failed run should be its own outcome. | confirmed by engineer | triage-workflow.json; TriageWorkflowTests |
| C40 | Running a kata always yields an outcome. Exit codes map as 0 completed, 122 budget, 124 timeout, 125 turn cap, 130 cancelled, anything else error. A completed run whose result file can't be read counts as error. The turn limit is raised to at least 1, and the timeout is passed through unchecked. | intent unknown | InProcessKataLauncher; KataExitCodeMapper; KataRunSpecWriter.cs. Kata's own limits are not in this repository. |

## Systems and integrations

- **Keycloak:** issues sign-in tokens. The service checks issuer and audience and reads scopes. The dev realm has one client for people and one for services, plus the six scopes, and is committed as a file shared by the dev loop and the tests.
- **Postgres:** the deployed store for everything: entities, history, commands, definitions, triage decisions and workflow runs. It also provides the per-entity lock, the workflow engine's own lock, and the startup schema lock.
- **MongoDB:** a fully built alternative store, selectable only by a reviewed code change.
- **Engine:** all orchestration. The catalog supplies it with pinned definition text.
- **Kata program:** started on the same machine as a child process for triage, with its verdict read from a result file. A run does not survive a restart.
- **Generated TypeScript client and OpenAPI document:** generated from the running API and committed. CI fails if they drift from the endpoints.
- **Docker Compose and Testcontainers:** dev-loop Postgres and Keycloak. The tests start their own containers and never use the dev ones.

## Known oddities

- Creating an entity with no `data` field (or `null`) most likely fails as an unexpected error (500) rather than invalid input, because that field is parsed without a guard. Found by reading the code; no test covers it. `seen in code` (CreateEntityEndpoint.cs:28-29)
- An explicit version can pin a deprecated definition (C26). The engineer called this a bug. `confirmed by engineer`
- A failed kata run is recorded as a remediation decision (C39). The engineer called this unintended. `confirmed by engineer`
- There is no tenancy: anyone with the right scope sees every entity, command and definition, and command ids are global, so one caller can read another's receipt or take its id first. Planned for slice 5B. `seen in code` (ROADMAP, ADR-0033)
- No endpoint starts a workflow, and a published workflow definition is stored but never made runnable; only the built-in triage is. A statechart activity that names any other workflow fails on entry, after the entity has already moved. `intent unknown` (WorkflowsInitializer)
- Triage runs only in tests: no endpoint starts it or reads its decisions. `seen in code`
- The Mongo path is fully built and tested but never selected, and the one-store test no longer proves it unreachable. `seen in code` (ADR-0021, ADR-0032)
- An event-type length limit exists only in the Postgres table (200 characters), so an over-long event type fails as a database error on Postgres and is accepted on Mongo. `intent unknown` (CommandsDbContext.cs:30)
- A numeric string such as "1" is accepted as a definition kind when publishing (it means statechart), while the list endpoints reject numbers. `seen in code`
- `dropped_stale` cannot result from an HTTP command; only internal timer events produce it. `seen in code` (ADR-0033)
- The commands and definitions tables are never pruned. `seen in code` (ADR-0031, ADR-0033)
- The database connection settings are also bound into a settings object that nothing reads, with an unused default database name of `shokunin`. `seen in code` (WorkflowsOptions)
- An unused anonymous-user class is kept as a record of the pre-authentication default. `seen in code` (ADR-0027 note)
- The statechart runtime is registered by the host but started by the Workflows module, so a host without that module would have an inert runtime. `seen in code` (ADR-0032, ROADMAP)
- The workflow engine's polling interval is 250 ms with no recorded reason. `intent unknown` (HostComposition.cs:276, 288)
- One service test is quarantined as flaky (issue #44). `seen in code`
