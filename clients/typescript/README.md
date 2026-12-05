# @satish-krishna/shokunin-client

Typed TypeScript HTTP client for the Shokunin orchestration API, targeting browsers, Tauri/Electron desktop apps, Node.js, and Bun.

## Installing from GitHub Packages

Configure `@satish-krishna` in your project's `.npmrc` (never commit tokens):

```ini
@satish-krishna:registry=https://npm.pkg.github.com
//npm.pkg.github.com/:_authToken=${SHOKUNIN_NUGET_TOKEN}
```

Then install:

```bash
npm install @satish-krishna/shokunin-client
```

## Usage

Create an isolated client with your Shokunin host URL and bearer token provider (OIDC JWT or desktop `LocalToken`):

```ts
import { createShokuninClient } from "@satish-krishna/shokunin-client";

const shokunin = createShokuninClient({
  baseUrl: "http://127.0.0.1:5055",
  getAccessToken: () => myLaunchToken,
});

// Discovery & definitions
const capabilities = await shokunin.getDiscoveryCapabilities();
const steps = await shokunin.listDiscoverySteps({ includeSchemas: true });
const definitions = await shokunin.listDefinitions({ type: "statechart" });

// Create root and child entities
await shokunin.createEntity({
  id: "app-core",
  definitionId: "application",
  data: { name: "Core Platform" },
});

await shokunin.createEntity({
  id: "mod-auth",
  definitionId: "module",
  parentId: "app-core",
  data: { name: "Authentication" },
});

// Query hierarchy and live child rollups
const roots = await shokunin.listEntities({ rootOnly: true });
const children = await shokunin.listEntities({ parentId: "app-core" });
const summary = await shokunin.getEntityChildrenSummary("app-core");
```

Or configure the default global client if calling the low-level generated functions from `shokuninComponents.ts`:

```ts
import {
  configureShokuninClient,
  shokuninModulesEntitiesTransportListEntitiesEndpoint,
} from "@satish-krishna/shokunin-client";

configureShokuninClient({
  baseUrl: "https://api.example.com/shokunin",
  getAccessToken: async () => await auth.getToken(),
});

const entities = await shokuninModulesEntitiesTransportListEntitiesEndpoint({});
```

## Client Methods

- **Definitions**: `listDefinitions`, `getLatestDefinition`, `getDefinitionVersion`, `publishDefinition`, `deprecateDefinition`
- **Entities & Hierarchy**: `listEntities` (supports `type`, `state`, `status`, `parentId`, `rootOnly`, `filter`, `sort`, `order`, `cursor`, `limit`), `getEntity`, `createEntity` (supports optional `parentId`), `getEntityTransitions`, `getEntityChildrenSummary`
- **Commands & Workflows**: `submitCommand`, `getCommand`, `getInstanceStatus`
- **Discovery**: `getDiscoveryCapabilities`, `listDiscoverySteps`, `getDiscoveryStep`, `listDiscoveryWorkflows`, `getDiscoveryWorkflow`
