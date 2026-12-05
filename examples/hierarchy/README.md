# Parent/Child Entity Hierarchy Example

This folder is a self-contained setup pack modeling a three-level **Application → Module → Feature / Bug** hierarchy purely as authored definitions and entity payloads, with zero domain-specific types in the Shokunin engine, service, or UI library.

![Shokunin Studio Entity Inspector showing app-core and its direct child modules](../../docs/images/studio-entities-hierarchy.png)

## Folder Contents

- `application.statechart.json` — root container (`idle` / `building` / `degraded` / `ready` / `deployed`)
- `module.statechart.json` — intermediate container (`idle` / `building` / `degraded` / `ready` / `released`) with `parentId` pointing to an `application`
- `feature.statechart.json` — work item (`backlog` -> `building` -> `verified` -> `done`, or `blocked`) with `parentId` pointing to a `module`
- `bug.statechart.json` — defect (`open` -> `fixing` -> `closed`) with `parentId` pointing to a `module`
- `entities.json` — ordered `POST /v1/entities` payloads seeding `app-core` -> `mod-auth` & `mod-billing` -> `feat-sso`, `bug-token-leak`, and `feat-invoices`
- `commands.json` — optional initial commands that move `feat-sso` into `building` and `feat-invoices` into `done`, letting `child.changed` trickle up to `mod-auth` (`degraded`), `mod-billing` (`ready`), and `app-core` (`degraded`)
- `setup.sh` — idempotent setup script (`curl` + `jq`) that publishes all four statecharts, creates the entities, and replays `commands.json` against any running Shokunin host

## Quick Setup Against a Running Shokunin Host

```bash
./examples/hierarchy/setup.sh http://127.0.0.1:5055
```

Pass `SHOKUNIN_TOKEN` if your host requires bearer authentication, or `--no-commands` to create the entities in their initial states without advancing `feat-sso` and `feat-invoices`:

```bash
SHOKUNIN_TOKEN="your-token" ./examples/hierarchy/setup.sh http://127.0.0.1:5055 --no-commands
```

![Shokunin Studio Entity Inspector showing mod-auth with Parent navigation and Direct Children](../../docs/images/studio-entities-module.png)

## How Upward Propagation Works

Whenever a child entity is created or commits a state/status change, Shokunin dispatches a coalesced `child.changed` event off-stack to its direct parent. Under the parent's per-entity lock, transition guards can inspect a live, read-only `children` rollup alongside `data`:

- `children.total` — total direct children
- `children.active` — direct children with status `inProgress` or `waitingOnHuman`
- `children.byState.<state>` — direct children currently in `<state>`
- `children.byStatus.<status>` — direct children by camelCase status (`inProgress`, `waitingOnHuman`, `completed`, `failed`, `timedOut`, always populated with `0` defaults)
- `children.byType.<entityType>` — per-type breakdown with `total`, `active`, `byState`, and `byStatus`

When a `module` transitions in response to a `feature` or `bug` change, its own transition notifies its parent `application`. When a `module` remains in its current state, propagation stops there. For full concurrency, crash-recovery, and storage indexing details, see [`docs/entity-hierarchies.md`](../../docs/entity-hierarchies.md).

## Querying the Hierarchy Over HTTP

- Create a child: `POST /v1/entities` with `"parentId": "<parent-id>"`
- List root entities: `GET /v1/entities?rootOnly=true`
- List direct children of a parent: `GET /v1/entities?parentId=<parent-id>`
- Read live child rollup counts: `GET /v1/entities/<parent-id>/children/summary`
