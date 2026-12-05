import type { ShokuninClient } from '@satish-krishna/shokunin-client';
import type {
  ChildSummaryModel,
  CommandReceiptModel,
  DefinitionDetailModel,
  DefinitionSummaryModel,
  DiscoveryCapabilitiesModel,
  DiscoveryStepModel,
  DiscoveryWorkflowModel,
  EntityRecordModel,
  EntityTransitionModel,
  WorkflowRunModel,
} from './models';

export interface StudioBackend {
  readonly mode: 'live' | 'demo';
  readonly label: string;

  getCapabilities(): Promise<DiscoveryCapabilitiesModel>;
  listDiscoverySteps(): Promise<DiscoveryStepModel[]>;
  listDiscoveryWorkflows(): Promise<DiscoveryWorkflowModel[]>;

  listDefinitions(query?: {
    type?: 'statechart' | 'workflow';
    includeDeprecated?: boolean;
    name?: string;
  }): Promise<DefinitionSummaryModel[]>;
  getLatestDefinition(id: string): Promise<DefinitionDetailModel>;
  getDefinitionVersion(id: string, version: number): Promise<DefinitionDetailModel>;
  publishDefinition(req: {
    id: string;
    kind: 'Statechart' | 'Workflow';
    text: string;
  }): Promise<{ definition: DefinitionDetailModel; created: boolean }>;
  deprecateDefinition(id: string, version: number): Promise<{ id: string; version: number; status: string }>;

  listEntities(query?: {
    type?: string;
    state?: string;
    status?: string;
    parentId?: string;
    rootOnly?: boolean;
    filter?: string;
    sort?: string;
    order?: string;
  }): Promise<EntityRecordModel[]>;
  getEntity(id: string): Promise<EntityRecordModel>;
  createEntity(req: {
    id: string;
    definitionId: string;
    version?: number;
    parentId?: string | null;
    data: Record<string, unknown>;
  }): Promise<EntityRecordModel>;
  getEntityTransitions(id: string): Promise<EntityTransitionModel[]>;
  getEntityChildrenSummary(id: string): Promise<ChildSummaryModel>;

  submitCommand(
    entityId: string,
    req: { commandId: string; event: string; payload?: Record<string, unknown> },
  ): Promise<CommandReceiptModel>;
  getCommand(id: string): Promise<CommandReceiptModel>;
  listTrackedCommands(): Promise<CommandReceiptModel[]>;

  getInstanceStatus(id: string): Promise<WorkflowRunModel>;
  listTrackedRuns(): Promise<WorkflowRunModel[]>;
  launchDemoRun?(workflowId: string): Promise<WorkflowRunModel>;
  completeDemoRun?(instanceId: string, emittedEvent: string | null, status: 'Complete' | 'Terminated'): Promise<void>;
}

/**
 * Live HTTP backend backed directly by `@satish-krishna/shokunin-client`.
 * Tracks submitted commands and looked-up workflow instances in session memory until
 * additive list endpoints (`GET /v1/instances`, `GET /v1/commands`) land on the service.
 */
export class HttpStudioBackend implements StudioBackend {
  readonly mode = 'live' as const;
  private readonly trackedCommands = new Map<string, CommandReceiptModel>();
  private readonly trackedRuns = new Map<string, WorkflowRunModel>();

  constructor(
    private readonly client: ShokuninClient,
    readonly label = 'Shokunin API',
  ) {}

  async getCapabilities(): Promise<DiscoveryCapabilitiesModel> {
    const res = await this.client.getDiscoveryCapabilities();
    return {
      expressionLanguages: {
        default: res.expressionLanguages?.default ?? 'jsonpath',
        supported: res.expressionLanguages?.supported ?? ['jsonpath', 'jmespath'],
      },
      statechart: {
        guardLanguage: res.statechart?.guardLanguage ?? 'jmespath',
        reservedEventPrefix: res.statechart?.reservedEventPrefix ?? 'activity.',
        systemEvents: (res.statechart?.systemEvents ?? []).map((e: { event?: string; description?: string }) => ({
          event: e.event ?? '',
          description: e.description ?? '',
        })),
      },
    };
  }

  async listDiscoverySteps(): Promise<DiscoveryStepModel[]> {
    const res = await this.client.listDiscoverySteps({ includeSchemas: true });
    return (res.items ?? []).map((s) => ({
      logicalName: s.logicalName ?? '',
      kind: s.kind ?? 'schemaStep',
      displayName: s.displayName ?? s.logicalName ?? '',
      description: s.description ?? '',
      category: s.category ?? 'General',
      tags: s.tags ?? [],
      version: s.version ?? null,
      icon: s.icon ?? null,
      deprecated: !!s.deprecated,
      deprecationReason: s.deprecationReason ?? null,
      capabilities: {
        isContainer: !!s.capabilities?.isContainer,
        allowsBodyWriteBack: !!s.capabilities?.allowsBodyWriteBack,
        supportsInputPath: !!s.capabilities?.supportsInputPath,
        supportsOutputPath: !!s.capabilities?.supportsOutputPath,
        supportsNext: s.capabilities?.supportsNext ?? true,
        supportsOutcomes: !!s.capabilities?.supportsOutcomes,
        supportsOnError: !!s.capabilities?.supportsOnError,
      },
      inputSchema: (s.inputSchema as Record<string, unknown> | null) ?? null,
      outputSchema: (s.outputSchema as Record<string, unknown> | null) ?? null,
      configSchema: (s.configSchema as Record<string, unknown> | null) ?? null,
      outputEnumFields: (s.outputEnumFields ?? []).map((ef) => ({
        path: ef.path ?? '',
        values: ef.values ?? [],
      })),
      defaultOutcomePath: s.defaultOutcomePath ?? null,
    }));
  }

  async listDiscoveryWorkflows(): Promise<DiscoveryWorkflowModel[]> {
    const res = await this.client.listDiscoveryWorkflows({ includeDeprecated: false });
    return (res.items ?? []).map((w) => ({
      id: w.id ?? '',
      catalogVersion: w.catalogVersion ?? null,
      definitionVersion: w.definitionVersion ?? 1,
      source: w.source ?? 'catalog',
      status: w.status ?? 'Active',
      displayName: w.displayName ?? w.id ?? '',
      description: w.description ?? '',
      category: w.category ?? 'General',
      tags: w.tags ?? [],
      inputLanguage: w.inputLanguage ?? 'jsonpath',
      emittedEvents: (w.emittedEvents ?? []).map((e) => ({
        event: e.event ?? '',
        description: e.description ?? undefined,
      })),
      referencedStepTypes: w.referencedStepTypes ?? [],
      missingStepTypes: w.missingStepTypes ?? [],
      stepCount: w.stepCount ?? 0,
      createdUtc: w.createdUtc ?? null,
    }));
  }

  async listDefinitions(query?: {
    type?: 'statechart' | 'workflow';
    includeDeprecated?: boolean;
    name?: string;
  }): Promise<DefinitionSummaryModel[]> {
    const res = await this.client.listDefinitions({
      type: query?.type,
      includeDeprecated: query?.includeDeprecated,
      name: query?.name,
    });
    return (res.items ?? []).map((d) => ({
      id: d.id ?? '',
      version: d.version ?? 1,
      kind: d.kind ?? 'Statechart',
      contentHash: d.contentHash ?? '',
      status: d.status ?? 'Active',
      createdUtc: d.createdUtc ?? '',
      createdBy: d.createdBy ?? null,
    }));
  }

  async getLatestDefinition(id: string): Promise<DefinitionDetailModel> {
    const d = await this.client.getLatestDefinition(id);
    return {
      id: d.id ?? id,
      version: d.version ?? 1,
      kind: d.kind ?? 'Statechart',
      text: d.text ?? '{}',
      contentHash: d.contentHash ?? '',
      status: d.status ?? 'Active',
      createdUtc: d.createdUtc ?? '',
      createdBy: d.createdBy ?? null,
    };
  }

  async getDefinitionVersion(id: string, version: number): Promise<DefinitionDetailModel> {
    const d = await this.client.getDefinitionVersion(id, version);
    return {
      id: d.id ?? id,
      version: d.version ?? version,
      kind: d.kind ?? 'Statechart',
      text: d.text ?? '{}',
      contentHash: d.contentHash ?? '',
      status: d.status ?? 'Active',
      createdUtc: d.createdUtc ?? '',
      createdBy: d.createdBy ?? null,
    };
  }

  async publishDefinition(req: {
    id: string;
    kind: 'Statechart' | 'Workflow';
    text: string;
  }): Promise<{ definition: DefinitionDetailModel; created: boolean }> {
    const d = await this.client.publishDefinition({ id: req.id, kind: req.kind, text: req.text });
    return {
      created: true,
      definition: {
        id: d.id ?? req.id,
        version: d.version ?? 1,
        kind: d.kind ?? req.kind,
        text: d.text ?? req.text,
        contentHash: d.contentHash ?? '',
        status: d.status ?? 'Active',
        createdUtc: d.createdUtc ?? new Date().toISOString(),
        createdBy: d.createdBy ?? null,
      },
    };
  }

  async deprecateDefinition(id: string, version: number): Promise<{ id: string; version: number; status: string }> {
    const res = await this.client.deprecateDefinition(id, version);
    return {
      id: res.id ?? id,
      version: res.version ?? version,
      status: res.status ?? 'Deprecated',
    };
  }

  async listEntities(query?: {
    type?: string;
    state?: string;
    status?: string;
    parentId?: string;
    rootOnly?: boolean;
    filter?: string;
    sort?: string;
    order?: string;
  }): Promise<EntityRecordModel[]> {
    const res = await this.client.listEntities({
      type: query?.type || undefined,
      state: query?.state || undefined,
      status: query?.status || undefined,
      parentId: query?.parentId || undefined,
      rootOnly: query?.rootOnly ?? undefined,
      filter: query?.filter || undefined,
      sort: query?.sort || undefined,
      order: query?.order || undefined,
    });
    return (res.items ?? []).map((e) => ({
      id: e.id ?? '',
      parentId: e.parentId ?? null,
      entityType: e.entityType ?? '',
      definitionId: e.definitionId ?? '',
      definitionVersion: e.definitionVersion ?? 1,
      state: e.state ?? '',
      status: e.status ?? '',
      seq: e.seq ?? 0,
      createdUtc: e.createdUtc ?? undefined,
      closedAt: e.closedAt ?? null,
      data: (e.data as Record<string, unknown> | null) ?? null,
    }));
  }

  async getEntity(id: string): Promise<EntityRecordModel> {
    const e = await this.client.getEntity(id);
    return {
      id: e.id ?? id,
      parentId: e.parentId ?? null,
      entityType: e.entityType ?? '',
      definitionId: e.definitionId ?? '',
      definitionVersion: e.definitionVersion ?? 1,
      state: e.state ?? '',
      status: e.status ?? '',
      seq: e.seq ?? 0,
      closedAt: e.closedAt ?? null,
      data: (e.data as unknown as Record<string, unknown> | null) ?? null,
    };
  }

  async createEntity(req: {
    id: string;
    definitionId: string;
    version?: number;
    parentId?: string | null;
    data: Record<string, unknown>;
  }): Promise<EntityRecordModel> {
    const e = await this.client.createEntity({
      id: req.id,
      definitionId: req.definitionId,
      version: req.version ?? null,
      parentId: req.parentId ?? null,
      data: req.data as unknown as void,
    });
    return {
      id: e.id ?? req.id,
      parentId: e.parentId ?? req.parentId ?? null,
      entityType: e.entityType ?? '',
      definitionId: e.definitionId ?? req.definitionId,
      definitionVersion: e.definitionVersion ?? req.version ?? 1,
      state: e.state ?? '',
      status: e.status ?? '',
      seq: e.seq ?? 1,
      closedAt: e.closedAt ?? null,
      data: (e.data as unknown as Record<string, unknown> | null) ?? req.data,
    };
  }

  async getEntityTransitions(id: string): Promise<EntityTransitionModel[]> {
    const items = await this.client.getEntityTransitions(id);
    return (items ?? []).map((t) => ({
      seq: t.seq ?? 0,
      from: t.from ?? '',
      event: t.event ?? '',
      guard: t.guard ?? null,
      to: t.to ?? '',
      by: t.by ?? null,
      at: t.at ?? '',
    }));
  }

  async getEntityChildrenSummary(id: string): Promise<ChildSummaryModel> {
    const res = await this.client.getEntityChildrenSummary(id);
    const byType: ChildSummaryModel['byType'] = {};
    for (const [type, entry] of Object.entries(res.byType ?? {})) {
      byType[type] = {
        total: entry.total ?? 0,
        active: entry.active ?? 0,
        byState: { ...(entry.byState ?? {}) },
        byStatus: { ...(entry.byStatus ?? {}) },
      };
    }
    return {
      total: res.total ?? 0,
      active: res.active ?? 0,
      byState: { ...(res.byState ?? {}) },
      byStatus: { ...(res.byStatus ?? {}) },
      byType,
    };
  }

  async submitCommand(
    entityId: string,
    req: { commandId: string; event: string; payload?: Record<string, unknown> },
  ): Promise<CommandReceiptModel> {
    const c = await this.client.submitCommand(entityId, {
      commandId: req.commandId,
      event: req.event,
      payload: (req.payload ?? null) as unknown as undefined,
    });
    const receipt: CommandReceiptModel = {
      commandId: c.commandId ?? req.commandId,
      entityId: c.entityId ?? entityId,
      event: c.event ?? req.event,
      status: c.status ?? 'pending',
      detail: c.detail ?? null,
      createdUtc: c.createdUtc ?? new Date().toISOString(),
      resolvedUtc: c.resolvedUtc ?? null,
    };
    this.trackedCommands.set(receipt.commandId, receipt);
    return receipt;
  }

  async getCommand(id: string): Promise<CommandReceiptModel> {
    const c = await this.client.getCommand(id);
    const receipt: CommandReceiptModel = {
      commandId: c.commandId ?? id,
      entityId: c.entityId ?? '',
      event: c.event ?? '',
      status: c.status ?? 'pending',
      detail: c.detail ?? null,
      createdUtc: c.createdUtc ?? '',
      resolvedUtc: c.resolvedUtc ?? null,
    };
    this.trackedCommands.set(receipt.commandId, receipt);
    return receipt;
  }

  async listTrackedCommands(): Promise<CommandReceiptModel[]> {
    return Array.from(this.trackedCommands.values()).sort((a, b) =>
      b.createdUtc.localeCompare(a.createdUtc),
    );
  }

  async getInstanceStatus(id: string): Promise<WorkflowRunModel> {
    const r = await this.client.getInstanceStatus(id);
    const run: WorkflowRunModel = {
      instanceId: r.instanceId ?? id,
      status: r.status ?? 'Runnable',
      data: (r.data as unknown as Record<string, unknown> | null) ?? null,
    };
    this.trackedRuns.set(run.instanceId, run);
    return run;
  }

  async listTrackedRuns(): Promise<WorkflowRunModel[]> {
    return Array.from(this.trackedRuns.values());
  }
}
