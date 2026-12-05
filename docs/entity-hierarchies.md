# Parent/Child Entity Hierarchies

Shokunin supports multi-level parent/child entity relationships as a domain-agnostic engine primitive. No domain shapes (`Application`, `Module`, `Feature`, `Bug`, etc.) live in the engine, service, or UI library — hierarchies are authored entirely in statechart JSON using three built-in building blocks: an immutable `parentId` link on entities, a live read-only `children` rollup context in JMESPath guards, and automatic off-stack bottom-up `child.changed` propagation.

![Shokunin Studio Entity Inspector showing the Application -> Module -> Feature/Bug hierarchy](images/studio-entities-hierarchy.png)

## How It Works

### 1. Immutable `parentId` Link

When creating an entity (`POST /v1/entities` or `IStatechartDispatcher.Create`), pass an optional `parentId` pointing to an existing entity. Shokunin validates the resource ID format, rejects self-parenting (`400`), rejects missing parents (`404`), and preserves `parentId` immutably across every subsequent transition write.

### 2. Live `children` Rollup in Guards

Whenever a statechart transition guard references `children` (or when dispatching `child.changed`), `ApplyTransitionStep` queries `IEntityQuery.SummarizeChildren(entityId)` under the parent's per-entity distributed lock and binds the live snapshot as `children` alongside `data` in the JMESPath evaluation context:

| Path | Type | Description |
| --- | --- | --- |
| `children.total` | `number` | Total direct children of the parent entity |
| `children.active` | `number` | Direct children whose status is `InProgress` or `WaitingOnHuman` |
| `children.byState.<state>` | `number` | Direct children currently in `<state>` (omitted when `0`; coalesce with `\|\| \`0\``) |
| `children.byStatus.<status>` | `number` | Direct children by camelCase status (`inProgress`, `waitingOnHuman`, `completed`, `failed`, `timedOut` — always pre-populated with `0` defaults) |
| `children.byType.<entityType>.total` | `number` | Direct children of `<entityType>` |
| `children.byType.<entityType>.active` | `number` | Active direct children of `<entityType>` |
| `children.byType.<entityType>.byState.<state>` | `number` | Direct children of `<entityType>` in `<state>` |
| `children.byType.<entityType>.byStatus.<status>` | `number` | Direct children of `<entityType>` by camelCase status |

Because JMESPath treats missing map keys as `null` and `null == \`0\`` evaluates to `false`, coalesce optional `byType.*` and `byState.*` paths when checking for zero:

```json
{
  "when": "(children.byType.bug.active || `0`) == `0` && (children.byType.feature.byState.blocked || `0`) == `0` && children.byStatus.failed == `0`",
  "to": "ready"
}
```

### 3. Automatic Bottom-Up `child.changed` Propagation

`child.changed` is a reserved system event (external `POST /v1/entities/{id}/commands` requests with any `child.*` event prefix are rejected with `400 Bad Request`). Whenever a child entity is created or commits a state/status change, `ParentNotificationCoordinator` (registered automatically by `ShokuninBuilder` as an `IEntityTransitionObserver`) notifies the child's direct parent off-stack:

- **Burst coalescing**: Multiple concurrent child transitions targeting the same parent coalesce through a per-parent gate and pending signal, so the parent evaluates the latest child rollup once rather than queueing redundant transitions.
- **No-op short-circuit**: Parents whose statechart does not declare a `child.changed` handler are skipped immediately; if a parent evaluates `child.changed` and remains in its current state, propagation stops at that level.
- **Multi-level trickle**: When a parent transitions (for example `module` moving from `degraded` to `ready`), its own committed transition triggers `OnTransitionCommitted`, cascading `child.changed` up to its grandparent (`application`).
- **`InProgress` deferral**: If a parent is currently running a state activity (`DispatchOutcome.Deferred`), the coordinator tracks the pending re-evaluation and retries once the parent settles.
- **Crash-restart reconciliation**: On host startup, `ShokuninRuntimeHostedService` runs `ParentNotificationCoordinator.ReconcileParentsAsync` after `ActivityStartupRecovery`, reconciling any parent whose child committed right before a process crash.

## Storage & Zero-Scan Indexing Across Providers

All four persistence providers implement `EntityQuery.ParentId`, `EntityQuery.RootOnly`, `SummarizeChildren`, and `ListParentIds` with indexed reads:

- **FileSystem**: `FileSystemEntityStore` maintains an in-memory secondary index (`parentId` -> child snapshots, seq-fenced against disk reads without holding locks across I/O). `SummarizeChildren` and `ListParentIds` perform zero disk scans, and `ListEntities(parentId / rootOnly)` reads only the matching entity files. See [`docs/persistence-stores.md`](persistence-stores.md).
- **PostgreSQL (EF Core)**: `entities` adds `parent_id` (`varchar(200) COLLATE "C"`) and composite covering index `ix_entities_parent_rollup` on `(parent_id, entity_type, state, status)` via migration `20261205120000_AddEntityParentId`. `SummarizeChildren` runs a single `GROUP BY` query.
- **MongoDB**: `EntityDocument` maps `parentId` with composite index `ix_entities_parent_rollup` created by `MongoStatechartSchemaInitializer`. `SummarizeChildren` executes a `$match` + `$group` aggregation pipeline.
- **In-Memory**: Indexed in-process over the concurrent entity dictionary.

## HTTP API & TypeScript Client

- **Create a child entity**: `POST /v1/entities` with `"parentId": "<parent-id>"`
- **List root entities**: `GET /v1/entities?rootOnly=true` (mutually exclusive with `parentId`; supplying both returns `400`)
- **List direct children**: `GET /v1/entities?parentId=<parent-id>`
- **Read live child rollup**: `GET /v1/entities/<parent-id>/children/summary` (requires `entities:read`)
- **Capabilities discovery**: `GET /v1/discovery/capabilities` advertises `child.changed` in `statechart.systemEvents`

```ts
import { createShokuninClient } from "@satish-krishna/shokunin-client";

const client = createShokuninClient({ baseUrl: "http://127.0.0.1:5055" });

await client.createEntity({
  id: "mod-auth",
  definitionId: "module",
  parentId: "app-core",
  data: { name: "Authentication" },
});

const roots = await client.listEntities({ rootOnly: true });
const children = await client.listEntities({ parentId: "app-core" });
const summary = await client.getEntityChildrenSummary("app-core");
```

## Turnkey Example Pack (`examples/hierarchy/`)

The repository includes a complete, runnable **Application → Module → Feature / Bug** example pack under [`examples/hierarchy/`](../examples/hierarchy/README.md) containing the four statechart JSON definitions, `entities.json`, `commands.json`, and an idempotent `setup.sh` script that populates any running Shokunin host in one command:

```bash
./examples/hierarchy/setup.sh http://127.0.0.1:5055
```

![Shokunin Studio Entity Inspector showing mod-auth with Parent link and Direct Children](images/studio-entities-module.png)
