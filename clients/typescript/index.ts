export * from "./shokuninFetcher";
export * from "./shokuninSchemas";
export * from "./shokuninComponents";

import {
  shokuninFetch,
  type ErrorWrapper,
  type ShokuninClientConfig,
} from "./shokuninFetcher";
import type * as Schemas from "./shokuninSchemas";
import type {
  ShokuninModulesDefinitionsTransportListDefinitionsEndpointQueryParams,
  ShokuninModulesDiscoveryTransportGetDiscoveryCapabilitiesEndpointQueryParams,
  ShokuninModulesDiscoveryTransportGetDiscoveryWorkflowEndpointQueryParams,
  ShokuninModulesDiscoveryTransportListDiscoveryStepsEndpointQueryParams,
  ShokuninModulesDiscoveryTransportListDiscoveryWorkflowsEndpointQueryParams,
  ShokuninModulesEntitiesTransportListEntitiesEndpointQueryParams,
} from "./shokuninComponents";

export type ListDefinitionsQuery =
  ShokuninModulesDefinitionsTransportListDefinitionsEndpointQueryParams;

export type ListEntitiesQuery =
  ShokuninModulesEntitiesTransportListEntitiesEndpointQueryParams;

export type ListDiscoveryStepsQuery =
  ShokuninModulesDiscoveryTransportListDiscoveryStepsEndpointQueryParams;

export type ListDiscoveryWorkflowsQuery =
  ShokuninModulesDiscoveryTransportListDiscoveryWorkflowsEndpointQueryParams;

export type GetDiscoveryWorkflowQuery =
  ShokuninModulesDiscoveryTransportGetDiscoveryWorkflowEndpointQueryParams;

export type GetDiscoveryCapabilitiesQuery =
  ShokuninModulesDiscoveryTransportGetDiscoveryCapabilitiesEndpointQueryParams;

export interface ShokuninClient {
  listDefinitions(
    query?: ListDefinitionsQuery,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDefinitionsTransportListDefinitionsResponse>;

  publishDefinition(
    body: Schemas.ShokuninModulesDefinitionsTransportPublishDefinitionRequest,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDefinitionsTransportDefinitionResponse>;

  getLatestDefinition(
    id: string,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDefinitionsTransportDefinitionResponse>;

  getDefinitionVersion(
    id: string,
    version: number,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDefinitionsTransportDefinitionResponse>;

  deprecateDefinition(
    id: string,
    version: number,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDefinitionsTransportDeprecateDefinitionResponse>;

  listDiscoverySteps(
    query?: ListDiscoveryStepsQuery,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDiscoveryTransportListDiscoveryStepsResponse>;

  getDiscoveryStep(
    logicalName: string,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDiscoveryTransportDiscoveryStepResponse>;

  listDiscoveryWorkflows(
    query?: ListDiscoveryWorkflowsQuery,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDiscoveryTransportListDiscoveryWorkflowsResponse>;

  getDiscoveryWorkflow(
    id: string,
    query?: GetDiscoveryWorkflowQuery,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDiscoveryTransportDiscoveryWorkflowDetailResponse>;

  getDiscoveryCapabilities(
    query?: GetDiscoveryCapabilitiesQuery,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesDiscoveryTransportDiscoveryCapabilitiesResponse>;

  createEntity(
    body: Schemas.ShokuninModulesEntitiesTransportCreateEntityRequest,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesEntitiesTransportEntityResponse>;

  listEntities(
    query?: ListEntitiesQuery,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesEntitiesTransportListEntitiesResponse>;

  getEntity(
    id: string,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesEntitiesTransportEntityResponse>;

  getEntityTransitions(
    id: string,
    signal?: AbortSignal,
  ): Promise<Schemas.SystemCollectionsGenericIReadOnlyListOfShokuninModulesEntitiesTransportTransitionResponse>;

  getEntityChildrenSummary(
    id: string,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesEntitiesTransportChildSummaryResponse>;

  submitCommand(
    entityId: string,
    body: Schemas.ShokuninModulesEntitiesTransportSubmitCommandRequest,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesEntitiesTransportCommandResponse>;

  getCommand(
    id: string,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesEntitiesTransportCommandResponse>;

  getInstanceStatus(
    id: string,
    signal?: AbortSignal,
  ): Promise<Schemas.ShokuninModulesWorkflowsTransportInstanceStatusResponse>;
}

/**
 * Creates an isolated, concurrency-safe Shokunin HTTP client bound to a specific `baseUrl` and
 * bearer token provider (Keycloak/OIDC JWT or desktop LocalToken).
 */
export function createShokuninClient(
  config: ShokuninClientConfig,
): ShokuninClient {
  const clientConfig: ShokuninClientConfig = {
    ...config,
    defaultHeaders: config.defaultHeaders
      ? { ...config.defaultHeaders }
      : undefined,
  };

  return {
    listDefinitions: (queryParams, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDefinitionsTransportListDefinitionsResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        ListDefinitionsQuery,
        {}
      >({
        url: "/v1/definitions",
        method: "get",
        queryParams,
        signal,
        clientConfig,
      }),

    publishDefinition: (body, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDefinitionsTransportDefinitionResponse,
        ErrorWrapper<undefined>,
        Schemas.ShokuninModulesDefinitionsTransportPublishDefinitionRequest,
        {},
        {},
        {}
      >({
        url: "/v1/definitions",
        method: "post",
        body,
        signal,
        clientConfig,
      }),

    getLatestDefinition: (id, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDefinitionsTransportDefinitionResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string }
      >({
        url: "/v1/definitions/{id}",
        method: "get",
        pathParams: { id },
        signal,
        clientConfig,
      }),

    getDefinitionVersion: (id, version, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDefinitionsTransportDefinitionResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string; version: number }
      >({
        url: "/v1/definitions/{id}/versions/{version}",
        method: "get",
        pathParams: { id, version },
        signal,
        clientConfig,
      }),

    deprecateDefinition: (id, version, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDefinitionsTransportDeprecateDefinitionResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string; version: number }
      >({
        url: "/v1/definitions/{id}/versions/{version}",
        method: "delete",
        pathParams: { id, version },
        signal,
        clientConfig,
      }),

    listDiscoverySteps: (queryParams, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDiscoveryTransportListDiscoveryStepsResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        ListDiscoveryStepsQuery,
        {}
      >({
        url: "/v1/discovery/steps",
        method: "get",
        queryParams,
        signal,
        clientConfig,
      }),

    getDiscoveryStep: (logicalName, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDiscoveryTransportDiscoveryStepResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { logicalName: string }
      >({
        url: "/v1/discovery/steps/{logicalName}",
        method: "get",
        pathParams: { logicalName },
        signal,
        clientConfig,
      }),

    listDiscoveryWorkflows: (queryParams, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDiscoveryTransportListDiscoveryWorkflowsResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        ListDiscoveryWorkflowsQuery,
        {}
      >({
        url: "/v1/discovery/workflows",
        method: "get",
        queryParams,
        signal,
        clientConfig,
      }),

    getDiscoveryWorkflow: (id, queryParams, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDiscoveryTransportDiscoveryWorkflowDetailResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        GetDiscoveryWorkflowQuery,
        { id: string }
      >({
        url: "/v1/discovery/workflows/{id}",
        method: "get",
        pathParams: { id },
        queryParams,
        signal,
        clientConfig,
      }),

    getDiscoveryCapabilities: (queryParams, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesDiscoveryTransportDiscoveryCapabilitiesResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        GetDiscoveryCapabilitiesQuery,
        {}
      >({
        url: "/v1/discovery/capabilities",
        method: "get",
        queryParams,
        signal,
        clientConfig,
      }),

    createEntity: (body, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesEntitiesTransportEntityResponse,
        ErrorWrapper<undefined>,
        Schemas.ShokuninModulesEntitiesTransportCreateEntityRequest,
        {},
        {},
        {}
      >({
        url: "/v1/entities",
        method: "post",
        body,
        signal,
        clientConfig,
      }),

    listEntities: (queryParams, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesEntitiesTransportListEntitiesResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        ListEntitiesQuery,
        {}
      >({
        url: "/v1/entities",
        method: "get",
        queryParams,
        signal,
        clientConfig,
      }),

    getEntity: (id, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesEntitiesTransportEntityResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string }
      >({
        url: "/v1/entities/{id}",
        method: "get",
        pathParams: { id },
        signal,
        clientConfig,
      }),

    getEntityTransitions: (id, signal) =>
      shokuninFetch<
        Schemas.SystemCollectionsGenericIReadOnlyListOfShokuninModulesEntitiesTransportTransitionResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string }
      >({
        url: "/v1/entities/{id}/transitions",
        method: "get",
        pathParams: { id },
        signal,
        clientConfig,
      }),

    getEntityChildrenSummary: (id, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesEntitiesTransportChildSummaryResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string }
      >({
        url: "/v1/entities/{id}/children/summary",
        method: "get",
        pathParams: { id },
        signal,
        clientConfig,
      }),

    submitCommand: (entityId, body, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesEntitiesTransportCommandResponse,
        ErrorWrapper<undefined>,
        Schemas.ShokuninModulesEntitiesTransportSubmitCommandRequest,
        {},
        {},
        { id: string }
      >({
        url: "/v1/entities/{id}/commands",
        method: "post",
        pathParams: { id: entityId },
        body,
        signal,
        clientConfig,
      }),

    getCommand: (id, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesEntitiesTransportCommandResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string }
      >({
        url: "/v1/commands/{id}",
        method: "get",
        pathParams: { id },
        signal,
        clientConfig,
      }),

    getInstanceStatus: (id, signal) =>
      shokuninFetch<
        Schemas.ShokuninModulesWorkflowsTransportInstanceStatusResponse,
        ErrorWrapper<undefined>,
        undefined,
        {},
        {},
        { id: string }
      >({
        url: "/v1/instances/{id}",
        method: "get",
        pathParams: { id },
        signal,
        clientConfig,
      }),
  };
}
