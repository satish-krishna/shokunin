import type { ShokuninClient } from '@satish-krishna/shokunin-client';
import type {
  CommandReceiptModel,
  DefinitionDetailModel,
  DefinitionSummaryModel,
  DiscoveryCapabilitiesModel,
  DiscoveryStepModel,
  DiscoveryWorkflowModel,
  EntityRecordModel,
  EntityTransitionModel,
  StatechartDefinitionModel,
  WorkflowDefinitionModel,
  WorkflowRunModel,
} from './models';
import { simulateStatechartEvent } from './simulator';
import { simpleContentHash } from './validators';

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
    filter?: string;
    sort?: string;
    order?: string;
  }): Promise<EntityRecordModel[]>;
  getEntity(id: string): Promise<EntityRecordModel>;
  createEntity(req: {
    id: string;
    definitionId: string;
    version?: number;
    data: Record<string, unknown>;
  }): Promise<EntityRecordModel>;
  getEntityTransitions(id: string): Promise<EntityTransitionModel[]>;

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
    filter?: string;
    sort?: string;
    order?: string;
  }): Promise<EntityRecordModel[]> {
    const res = await this.client.listEntities({
      type: query?.type || undefined,
      state: query?.state || undefined,
      status: query?.status || undefined,
      filter: query?.filter || undefined,
      sort: query?.sort || undefined,
      order: query?.order || undefined,
    });
    return (res.items ?? []).map((e) => ({
      id: e.id ?? '',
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
    data: Record<string, unknown>;
  }): Promise<EntityRecordModel> {
    const e = await this.client.createEntity({
      id: req.id,
      definitionId: req.definitionId,
      version: req.version ?? null,
      data: req.data as unknown as void,
    });
    return {
      id: e.id ?? req.id,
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

// ---------- Interactive Stateful In-Memory Demo Backend ----------

const DEMO_STEPS: DiscoveryStepModel[] = [
  {
    logicalName: 'http-call',
    kind: 'schemaStep',
    displayName: 'HTTP Call',
    description: 'Sends an HTTP request configured from workflow data and writes status and response body.',
    category: 'Integration',
    tags: ['http', 'rest'],
    version: '1.0.0',
    icon: 'globe',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: true, supportsOutputPath: true, supportsNext: true, supportsOutcomes: true, supportsOnError: true },
    outputEnumFields: [],
  },
  {
    logicalName: 'run-ci-suite',
    kind: 'schemaStep',
    displayName: 'Run CI Suite',
    description: 'Runs automated build and tests and returns verdict enum (passed, flaky, failed).',
    category: 'Domain',
    tags: ['ci', 'build'],
    version: '1.2.0',
    icon: 'check-circle',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: true, supportsOutputPath: true, supportsNext: true, supportsOutcomes: true, supportsOnError: true },
    outputEnumFields: [{ path: '$.ci.verdict', values: ['passed', 'flaky', 'failed'] }],
    defaultOutcomePath: '$.ci.verdict',
  },
  {
    logicalName: 'score-risk',
    kind: 'schemaStep',
    displayName: 'Score Risk',
    description: 'Evaluates order risk policy and returns decision enum (approve, review, reject).',
    category: 'Domain',
    tags: ['policy', 'scoring'],
    version: '2.0.0',
    icon: 'shield',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: true, supportsOutputPath: true, supportsNext: true, supportsOutcomes: true, supportsOnError: true },
    outputEnumFields: [{ path: '$.score.decision', values: ['approve', 'review', 'reject'] }],
    defaultOutcomePath: '$.score.decision',
  },
  {
    logicalName: 'send-notification',
    kind: 'schemaStep',
    displayName: 'Send Notification',
    description: 'Dispatches a Slack or email alert (side-effect step).',
    category: 'Integration',
    tags: ['notify'],
    version: '1.0.0',
    icon: 'bell',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: true, supportsOutputPath: true, supportsNext: true, supportsOutcomes: false, supportsOnError: true },
    outputEnumFields: [],
  },
  {
    logicalName: 'emit-activity-event',
    kind: 'schemaStep',
    displayName: 'Set Activity Outcome',
    description: 'Writes terminal { event, payload } fields so ActivityOutcomeDispatcher routes back.',
    category: 'Domain',
    tags: ['statechart', 'outcome'],
    version: '1.0.0',
    icon: 'send',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: true, supportsOutputPath: true, supportsNext: true, supportsOutcomes: false, supportsOnError: true },
    outputEnumFields: [],
  },
  // All 9 Built-in Shapes from BuiltInStepShapeCatalog.cs
  {
    logicalName: 'foreach',
    kind: 'builtIn',
    displayName: 'For Each',
    description: 'Iterates over an array of objects with a side-effect-only body per item.',
    category: 'Control Flow',
    tags: ['loop', 'container'],
    version: '1.0.0',
    icon: 'repeat',
    deprecated: false,
    capabilities: { isContainer: true, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'if',
    kind: 'builtIn',
    displayName: 'If',
    description: 'Evaluates a boolean predicate and runs nested body when true.',
    category: 'Control Flow',
    tags: ['conditional', 'container'],
    version: '1.0.0',
    icon: 'git-branch',
    deprecated: false,
    capabilities: { isContainer: true, allowsBodyWriteBack: true, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'while',
    kind: 'builtIn',
    displayName: 'While',
    description: 'Repeats nested body while a boolean predicate evaluates to true.',
    category: 'Control Flow',
    tags: ['loop', 'container'],
    version: '1.0.0',
    icon: 'refresh-cw',
    deprecated: false,
    capabilities: { isContainer: true, allowsBodyWriteBack: true, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'parallel',
    kind: 'builtIn',
    displayName: 'Parallel',
    description: 'Executes side-effect-only step branches concurrently and joins.',
    category: 'Control Flow',
    tags: ['concurrency', 'container'],
    version: '1.0.0',
    icon: 'columns',
    deprecated: false,
    capabilities: { isContainer: true, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'delay',
    kind: 'builtIn',
    displayName: 'Delay',
    description: 'Pauses workflow execution for a TimeSpan or path-bound duration.',
    category: 'Timers',
    tags: ['timer'],
    version: '1.0.0',
    icon: 'clock',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'recur',
    kind: 'builtIn',
    displayName: 'Recur',
    description: 'Runs a side-effect-only body on an interval until stop predicate holds.',
    category: 'Timers',
    tags: ['timer', 'container'],
    version: '1.0.0',
    icon: 'repeat',
    deprecated: false,
    capabilities: { isContainer: true, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'schedule',
    kind: 'builtIn',
    displayName: 'Schedule',
    description: 'Schedules a detached side-effect-only body after a delay (fire-and-forget).',
    category: 'Timers',
    tags: ['timer', 'container'],
    version: '1.0.0',
    icon: 'calendar-clock',
    deprecated: false,
    capabilities: { isContainer: true, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'waitFor',
    kind: 'builtIn',
    displayName: 'Wait For Event',
    description: 'Parks execution until a named external event matching key arrives.',
    category: 'Events',
    tags: ['events', 'async'],
    version: '1.0.0',
    icon: 'bell',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: true, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
  {
    logicalName: 'publishEvent',
    kind: 'builtIn',
    displayName: 'Publish Event',
    description: 'Emits a named external event with correlation key and optional payload.',
    category: 'Events',
    tags: ['events', 'async'],
    version: '1.0.0',
    icon: 'send',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: false },
    outputEnumFields: [],
  },
];

export class DemoStudioBackend implements StudioBackend {
  readonly mode = 'demo' as const;
  readonly label = 'Interactive Demo Store';

  private readonly definitions: DefinitionDetailModel[] = [];
  private readonly entities: Array<EntityRecordModel & { transitions: EntityTransitionModel[] }> = [];
  private readonly commands: Array<CommandReceiptModel & { fingerprint: string }> = [];
  private readonly runs: WorkflowRunModel[] = [];

  constructor() {
    this.seed();
  }

  private seed(): void {
    const featureSc: StatechartDefinitionModel = {
      entityType: 'feature',
      version: 1,
      metadata: {
        displayName: 'Feature Delivery Lifecycle',
        description: 'Drives a feature from PRD approval through CI build, human QA review with SLA escalation, and release.',
        category: 'Engineering',
        tags: ['sdlc', 'ci', 'human-in-the-loop'],
      },
      dataSchema: {
        type: 'object',
        properties: {
          title: { type: 'string' },
          riskTier: { type: 'string', enum: ['low', 'medium', 'high'] },
          approvals: { type: 'number' },
          branch: { type: 'string' },
          expedite: { type: 'boolean' },
        },
        required: ['title', 'riskTier'],
      },
      initial: 'draft',
      states: {
        draft: {
          on: {
            'prd.approved': [
              { when: "riskTier == 'high' && approvals < `2`", to: 'qa_review' },
              { to: 'building' },
            ],
            'feature.cancelled': [{ to: 'cancelled' }],
          },
        },
        building: {
          activity: 'run-ci-pipeline',
          deadline: { after: 'PT30M', emit: 'build.timed_out' },
          on: {
            'build.succeeded': [{ to: 'qa_review' }],
            'build.failed': [{ to: 'rework' }],
            'build.timed_out': [{ to: 'rework' }],
            'activity.failed': [{ to: 'rework' }],
          },
        },
        qa_review: {
          deadline: { after: 'PT24H', emit: 'qa.escalated' },
          on: {
            'qa.approved': [
              { when: "riskTier == 'low'", to: 'released' },
              { when: 'approvals >= `2`', to: 'released' },
              { to: 'qa_review' },
            ],
            'qa.rejected': [{ to: 'rework' }],
            'qa.escalated': [{ to: 'rework' }],
          },
        },
        rework: {
          on: {
            'rework.submitted': [{ to: 'building' }],
            'feature.cancelled': [{ to: 'cancelled' }],
          },
        },
        released: { terminal: true, on: {} },
        cancelled: { terminal: true, on: {} },
      },
    };

    const orderSc: StatechartDefinitionModel = {
      entityType: 'order',
      version: 1,
      metadata: {
        displayName: 'Order Fulfillment',
        description: 'Scores orders, escalates high-value reviews, and fulfills approved orders.',
        category: 'Commerce',
        tags: ['orders', 'risk'],
      },
      dataSchema: {
        type: 'object',
        properties: {
          amount: { type: 'number' },
          currency: { type: 'string' },
          customerTier: { type: 'string', enum: ['standard', 'enterprise'] },
        },
        required: ['amount'],
      },
      initial: 'received',
      states: {
        received: { on: { 'order.submitted': [{ to: 'scoring' }] } },
        scoring: {
          activity: 'notify-stakeholders',
          on: {
            'score.approved': [{ to: 'fulfilled' }],
            'score.review': [{ to: 'manual_review' }],
            'score.rejected': [{ to: 'rejected' }],
          },
        },
        manual_review: {
          deadline: { after: 'PT4H', emit: 'review.expired' },
          on: {
            'review.approved': [{ to: 'fulfilled' }],
            'review.rejected': [{ to: 'rejected' }],
            'review.expired': [{ to: 'rejected' }],
          },
        },
        fulfilled: { terminal: true, on: {} },
        rejected: { terminal: true, on: {} },
      },
    };

    const ciWf: WorkflowDefinitionModel = {
      id: 'run-ci-pipeline',
      version: 1,
      inputLanguage: 'jsonpath',
      metadata: {
        displayName: 'Run CI Pipeline',
        description: 'Runs CI suite, branches on verdict enum, pauses on flaky runs, and emits build outcome.',
        category: 'Engineering',
        tags: ['ci', 'activity'],
        emittedEvents: [
          { event: 'build.succeeded', description: 'CI checks passed.' },
          { event: 'build.failed', description: 'CI checks failed or exhausted retries.' },
        ],
      },
      steps: [
        {
          id: 'execute-ci',
          stepType: 'run-ci-suite',
          inputPath: '$.feature',
          outputPath: '$.ci',
          outcomeFrom: '$.ci.verdict',
          outcomes: { passed: 'emit-success', flaky: 'cooldown-delay', failed: 'emit-failure' },
          default: 'emit-failure',
          onError: { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'terminate' },
        },
        { id: 'cooldown-delay', stepType: 'delay', delay: '00:02:00', next: 'recheck-gate' },
        {
          id: 'recheck-gate',
          stepType: 'if',
          if: '$.feature.expedite',
          do: [{ id: 'ping-oncall', stepType: 'send-notification', inputPath: '$.feature' }],
          next: 'emit-success',
        },
        { id: 'emit-success', stepType: 'emit-activity-event', inputPath: '$.ci', outputPath: '$', onError: { behavior: 'terminate' } },
        { id: 'emit-failure', stepType: 'emit-activity-event', inputPath: '$.ci', outputPath: '$', onError: { behavior: 'terminate' } },
      ],
    };

    const notifyWf: WorkflowDefinitionModel = {
      id: 'notify-stakeholders',
      version: 1,
      inputLanguage: 'jmespath',
      metadata: {
        displayName: 'Notify & Score Stakeholders',
        description: 'Scores risk, fans out parallel notifications, and parks on manual acknowledgement.',
        category: 'Commerce',
        tags: ['notify', 'foreach', 'waitFor'],
        emittedEvents: [
          { event: 'score.approved', description: 'Risk approved.' },
          { event: 'score.review', description: 'Manual review requested.' },
          { event: 'score.rejected', description: 'Risk rejected.' },
        ],
      },
      steps: [
        {
          id: 'evaluate-risk',
          stepType: 'score-risk',
          inputPath: 'order',
          outputPath: '$.score',
          outcomeFrom: 'score.decision',
          outcomes: { approve: 'fanout-notify', review: 'wait-webhook', reject: 'emit-score' },
          onError: { behavior: 'retry', retryInterval: '00:00:15', maxRetries: 3, onExhausted: 'suspend' },
        },
        {
          id: 'fanout-notify',
          stepType: 'foreach',
          foreach: 'order.stakeholders',
          runParallel: true,
          do: [{ id: 'send-alert', stepType: 'send-notification', inputPath: 'contact' }],
          next: 'emit-score',
        },
        {
          id: 'wait-webhook',
          stepType: 'waitFor',
          waitFor: { event: 'risk.manual_ack', key: '$.order.id' },
          outputPath: '$.ack',
          next: 'emit-score',
        },
        { id: 'emit-score', stepType: 'emit-activity-event', inputPath: 'score', outputPath: '$', onError: { behavior: 'terminate' } },
      ],
    };

    const addDef = (id: string, version: number, kind: 'Statechart' | 'Workflow', obj: unknown) => {
      const text = JSON.stringify(obj, null, 2);
      this.definitions.push({
        id,
        version,
        kind,
        text,
        contentHash: simpleContentHash(text),
        status: 'Active',
        createdUtc: '2026-12-03T18:20:00Z',
        createdBy: 'user:satish',
      });
    };

    addDef('feature-delivery', 3, 'Statechart', featureSc);
    addDef('order-fulfillment', 1, 'Statechart', orderSc);
    addDef('run-ci-pipeline', 2, 'Workflow', ciWf);
    addDef('notify-stakeholders', 1, 'Workflow', notifyWf);

    this.entities.push(
      {
        id: 'feat-1042',
        entityType: 'feature',
        definitionId: 'feature-delivery',
        definitionVersion: 3,
        state: 'building',
        status: 'InProgress',
        seq: 2,
        createdUtc: '2026-12-04T12:15:00Z',
        closedAt: null,
        data: { title: 'Foblex Flow + Monaco Studio', riskTier: 'medium', approvals: 2, branch: 'feat/studio-ui', expedite: true },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'draft', by: 'user:satish', at: '2026-12-04T12:15:00Z' },
          { seq: 2, from: 'draft', event: 'prd.approved', guard: null, to: 'building', by: 'user:satish', at: '2026-12-04T12:18:22Z' },
        ],
      },
      {
        id: 'feat-1039',
        entityType: 'feature',
        definitionId: 'feature-delivery',
        definitionVersion: 3,
        state: 'qa_review',
        status: 'WaitingOnHuman',
        seq: 2,
        createdUtc: '2026-12-04T09:42:00Z',
        closedAt: null,
        data: { title: 'FileSystem Provider Auth', riskTier: 'high', approvals: 1, branch: 'feat/fs-auth', expedite: false },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'draft', by: 'user:satish', at: '2026-12-04T09:42:00Z' },
          { seq: 2, from: 'draft', event: 'prd.approved', guard: "riskTier == 'high' && approvals < `2`", to: 'qa_review', by: 'user:satish', at: '2026-12-04T09:44:10Z' },
        ],
      },
      {
        id: 'ord-8821',
        entityType: 'order',
        definitionId: 'order-fulfillment',
        definitionVersion: 1,
        state: 'manual_review',
        status: 'WaitingOnHuman',
        seq: 3,
        createdUtc: '2026-12-04T11:50:00Z',
        closedAt: null,
        data: { amount: 24500, currency: 'USD', customerTier: 'enterprise' },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'received', by: 'svc:checkout', at: '2026-12-04T11:50:00Z' },
          { seq: 2, from: 'received', event: 'order.submitted', guard: null, to: 'scoring', by: 'svc:checkout', at: '2026-12-04T11:50:02Z' },
          { seq: 3, from: 'scoring', event: 'score.review', guard: null, to: 'manual_review', by: 'svc:activity-spine', at: '2026-12-04T11:50:19Z' },
        ],
      },
    );

    this.runs.push(
      {
        instanceId: 'wf-run-7091a',
        workflowId: 'run-ci-pipeline',
        workflowVersion: 2,
        status: 'Runnable',
        parentEntityId: 'feat-1042',
        parentState: 'building',
        armedSeq: 2,
        startedUtc: '2026-12-04T12:18:23Z',
        completedUtc: null,
        stepsTrace: [{ stepId: 'execute-ci', stepType: 'run-ci-suite', status: 'Running', durationMs: 4210 }],
        data: { feature: { title: 'Foblex Flow + Monaco Studio', branch: 'feat/studio-ui' }, ci: { verdict: null } },
      },
      {
        instanceId: 'wf-run-6940c',
        workflowId: 'notify-stakeholders',
        workflowVersion: 1,
        status: 'Complete',
        parentEntityId: 'ord-8821',
        parentState: 'scoring',
        armedSeq: 2,
        startedUtc: '2026-12-04T11:50:03Z',
        completedUtc: '2026-12-04T11:50:18Z',
        stepsTrace: [
          { stepId: 'evaluate-risk', stepType: 'score-risk', status: 'Complete', durationMs: 420 },
          { stepId: 'wait-webhook', stepType: 'waitFor', status: 'Complete', durationMs: 14100 },
          { stepId: 'emit-score', stepType: 'emit-activity-event', status: 'Complete', durationMs: 35 },
        ],
        data: { order: { id: 'ord-8821', amount: 24500 }, score: { decision: 'review' }, event: 'score.review' },
      },
    );

    this.commands.push({
      commandId: 'cmd-7c210b',
      entityId: 'feat-1042',
      event: 'prd.approved',
      status: 'applied',
      detail: 'Transitioned draft → building (seq 2); launched activity run-ci-pipeline.',
      createdUtc: '2026-12-04T12:18:22Z',
      resolvedUtc: '2026-12-04T12:18:22Z',
      fingerprint: simpleContentHash(JSON.stringify(['feat-1042', 'prd.approved', {}])),
    });
  }

  async getCapabilities(): Promise<DiscoveryCapabilitiesModel> {
    return {
      expressionLanguages: { default: 'jsonpath', supported: ['jsonpath', 'jmespath'] },
      statechart: {
        guardLanguage: 'jmespath',
        reservedEventPrefix: 'activity.',
        systemEvents: [
          { event: 'activity.failed', description: 'Emitted when a state activity workflow faults or terminates.' },
          { event: 'activity.settled', description: 'Emitted when a state activity finishes without an explicit event.' },
        ],
      },
    };
  }

  async listDiscoverySteps(): Promise<DiscoveryStepModel[]> {
    return DEMO_STEPS.map((s) => ({ ...s }));
  }

  async listDiscoveryWorkflows(): Promise<DiscoveryWorkflowModel[]> {
    const latest = await this.listDefinitions({ type: 'workflow', includeDeprecated: false });
    return latest.map((summary) => {
      const detail = this.definitions.find((d) => d.id === summary.id && d.version === summary.version)!;
      const parsed = JSON.parse(detail.text) as WorkflowDefinitionModel;
      return {
        id: summary.id,
        catalogVersion: summary.version,
        definitionVersion: parsed.version,
        source: 'catalog',
        status: summary.status,
        displayName: parsed.metadata?.displayName ?? summary.id,
        description: parsed.metadata?.description ?? '',
        category: parsed.metadata?.category ?? 'General',
        tags: parsed.metadata?.tags ?? [],
        inputLanguage: parsed.inputLanguage ?? 'jsonpath',
        emittedEvents: parsed.metadata?.emittedEvents ?? [],
        referencedStepTypes: parsed.steps.map((s) => s.stepType),
        missingStepTypes: [],
        stepCount: parsed.steps.length,
        createdUtc: summary.createdUtc,
      };
    });
  }

  async listDefinitions(query?: {
    type?: 'statechart' | 'workflow';
    includeDeprecated?: boolean;
    name?: string;
  }): Promise<DefinitionSummaryModel[]> {
    const filtered = this.definitions.filter((d) => {
      if (query?.type && d.kind.toLowerCase() !== query.type.toLowerCase()) return false;
      if (!query?.includeDeprecated && d.status === 'Deprecated') return false;
      if (query?.name && !d.id.toLowerCase().includes(query.name.toLowerCase())) return false;
      return true;
    });
    const latestById = new Map<string, DefinitionDetailModel>();
    for (const d of filtered) {
      const prev = latestById.get(d.id);
      if (!prev || d.version > prev.version) latestById.set(d.id, d);
    }
    return Array.from(latestById.values())
      .sort((a, b) => b.createdUtc.localeCompare(a.createdUtc))
      .map(({ text: _t, ...summary }) => summary);
  }

  async getLatestDefinition(id: string): Promise<DefinitionDetailModel> {
    const matches = this.definitions.filter((d) => d.id === id && d.status === 'Active');
    if (matches.length === 0) throw new Error(`Definition "${id}" not found.`);
    matches.sort((a, b) => b.version - a.version);
    return { ...matches[0] };
  }

  async getDefinitionVersion(id: string, version: number): Promise<DefinitionDetailModel> {
    const found = this.definitions.find((d) => d.id === id && d.version === version);
    if (!found) throw new Error(`Definition "${id}@v${version}" not found.`);
    return { ...found };
  }

  async publishDefinition(req: {
    id: string;
    kind: 'Statechart' | 'Workflow';
    text: string;
  }): Promise<{ definition: DefinitionDetailModel; created: boolean }> {
    const hash = simpleContentHash(req.text);
    const allForId = this.definitions.filter((d) => d.id === req.id);
    allForId.sort((a, b) => b.version - a.version);
    const latest = allForId[0];
    if (latest && latest.status === 'Active' && latest.contentHash === hash) {
      return { definition: { ...latest }, created: false };
    }
    const nextVersion = latest ? latest.version + 1 : 1;
    const record: DefinitionDetailModel = {
      id: req.id,
      version: nextVersion,
      kind: req.kind,
      text: req.text,
      contentHash: hash,
      status: 'Active',
      createdUtc: new Date().toISOString(),
      createdBy: 'user:satish',
    };
    this.definitions.push(record);
    return { definition: { ...record }, created: true };
  }

  async deprecateDefinition(id: string, version: number): Promise<{ id: string; version: number; status: string }> {
    const found = this.definitions.find((d) => d.id === id && d.version === version);
    if (!found) throw new Error(`Definition "${id}@v${version}" not found.`);
    found.status = 'Deprecated';
    return { id, version, status: 'Deprecated' };
  }

  async listEntities(query?: {
    type?: string;
    state?: string;
    status?: string;
    filter?: string;
    sort?: string;
    order?: string;
  }): Promise<EntityRecordModel[]> {
    const out = this.entities.filter((e) => {
      if (query?.type && e.entityType !== query.type) return false;
      if (query?.state && e.state !== query.state) return false;
      if (query?.status && e.status !== query.status) return false;
      if (query?.filter) {
        const q = query.filter.toLowerCase();
        const hay = `${e.id} ${e.state} ${JSON.stringify(e.data ?? {})}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });
    if (query?.sort === 'id') {
      out.sort((a, b) => (query.order === 'desc' ? b.id.localeCompare(a.id) : a.id.localeCompare(b.id)));
    } else {
      out.sort((a, b) => (b.createdUtc ?? '').localeCompare(a.createdUtc ?? ''));
    }
    return out.map(({ transitions: _t, ...e }) => ({ ...e }));
  }

  async getEntity(id: string): Promise<EntityRecordModel> {
    const found = this.entities.find((e) => e.id === id);
    if (!found) throw new Error(`Entity "${id}" not found.`);
    const { transitions: _t, ...e } = found;
    return { ...e, data: e.data ? { ...e.data } : null };
  }

  async createEntity(req: {
    id: string;
    definitionId: string;
    version?: number;
    data: Record<string, unknown>;
  }): Promise<EntityRecordModel> {
    if (this.entities.some((e) => e.id === req.id)) {
      throw new Error(`409 Conflict: Entity "${req.id}" already exists.`);
    }
    const defRecord = req.version
      ? await this.getDefinitionVersion(req.definitionId, req.version)
      : await this.getLatestDefinition(req.definitionId);
    if (defRecord.kind !== 'Statechart') {
      throw new Error('400 Bad Request: Only a statechart definition can back an entity (Rule C25).');
    }
    if (defRecord.status === 'Deprecated') {
      throw new Error('400 Bad Request: Cannot pin a new entity to a deprecated version (Rule C26).');
    }
    const sc = JSON.parse(defRecord.text) as StatechartDefinitionModel;
    const initDef = sc.states[sc.initial];
    if (initDef?.activity) {
      throw new Error('400 Bad Request: Initial state cannot declare an activity (Rule C22).');
    }
    const now = new Date().toISOString();
    const row: EntityRecordModel & { transitions: EntityTransitionModel[] } = {
      id: req.id,
      entityType: sc.entityType,
      definitionId: defRecord.id,
      definitionVersion: defRecord.version,
      state: sc.initial,
      status: initDef?.terminal ? 'Completed' : 'WaitingOnHuman',
      seq: 1,
      createdUtc: now,
      closedAt: initDef?.terminal ? now : null,
      data: { ...req.data },
      transitions: [{ seq: 1, from: '(created)', event: '(init)', guard: null, to: sc.initial, by: 'user:satish', at: now }],
    };
    this.entities.unshift(row);
    const { transitions: _t, ...summary } = row;
    return summary;
  }

  async getEntityTransitions(id: string): Promise<EntityTransitionModel[]> {
    const found = this.entities.find((e) => e.id === id);
    if (!found) throw new Error(`Entity "${id}" not found.`);
    return found.transitions.map((t) => ({ ...t }));
  }

  async submitCommand(
    entityId: string,
    req: { commandId: string; event: string; payload?: Record<string, unknown> },
  ): Promise<CommandReceiptModel> {
    if (req.event.startsWith('activity.')) {
      throw new Error('400 Bad Request: Event types starting with "activity." are reserved (Rule C30).');
    }
    const ent = this.entities.find((e) => e.id === entityId);
    if (!ent) throw new Error(`404 Not Found: Entity "${entityId}" not found.`);

    const fp = simpleContentHash(JSON.stringify([entityId, req.event, req.payload ?? {}]));
    const existing = this.commands.find((c) => c.commandId === req.commandId);
    if (existing) {
      if (existing.fingerprint !== fp) {
        throw new Error(`409 Conflict: Command ID "${req.commandId}" already used with different content (Rule C33).`);
      }
      const { fingerprint: _f, ...receipt } = existing;
      return { ...receipt };
    }

    const res = await this.dispatchToEntity(ent, req.event, req.payload ?? {}, 'user:satish');
    const now = new Date().toISOString();
    const record = {
      commandId: req.commandId,
      entityId,
      event: req.event,
      status: res.status,
      detail: res.detail,
      createdUtc: now,
      resolvedUtc: now,
      fingerprint: fp,
    };
    this.commands.unshift(record);
    const { fingerprint: _f, ...receipt } = record;
    return receipt;
  }

  private async dispatchToEntity(
    ent: EntityRecordModel & { transitions: EntityTransitionModel[] },
    event: string,
    payload: Record<string, unknown>,
    actor: string,
  ): Promise<{ status: string; detail: string }> {
    const defRecord = await this.getDefinitionVersion(ent.definitionId, ent.definitionVersion);
    const sc = JSON.parse(defRecord.text) as StatechartDefinitionModel;
    const merged: Record<string, unknown> = { ...(ent.data ?? {}), ...payload };
    const sim = simulateStatechartEvent(sc, ent.state, merged, event);

    if (sim.status === 'dropped_unhandled') {
      if (event === 'activity.failed') {
        ent.status = 'Failed';
        ent.closedAt = new Date().toISOString();
        return { status: 'applied', detail: `Unhandled activity.failed marked ${ent.id} as Failed (Rule C30).` };
      }
      return { status: 'dropped_unhandled', detail: sim.detail };
    }

    const targetDef = sc.states[sim.to];
    const now = new Date().toISOString();
    ent.data = merged;
    ent.state = sim.to;
    ent.seq += 1;
    ent.status = targetDef?.terminal ? 'Completed' : targetDef?.activity ? 'InProgress' : 'WaitingOnHuman';
    ent.closedAt = targetDef?.terminal ? now : null;
    ent.transitions.push({
      seq: ent.seq,
      from: sim.from,
      event,
      guard: sim.guard,
      to: sim.to,
      by: actor,
      at: now,
    });

    let detail = sim.detail;
    if (targetDef?.activity && !targetDef.terminal) {
      const run = await this.launchActivityRun(targetDef.activity, ent.id, sim.to, ent.seq, merged);
      detail += ` Launched activity ${targetDef.activity} (${run.instanceId}).`;
    }
    return { status: 'applied', detail };
  }

  private async launchActivityRun(
    workflowId: string,
    parentEntityId: string | null,
    parentState: string | null,
    armedSeq: number | null,
    data: Record<string, unknown>,
  ): Promise<WorkflowRunModel> {
    let wfVersion = 1;
    let firstStep = { id: 'start', stepType: 'step' };
    try {
      const wfDef = await this.getLatestDefinition(workflowId);
      wfVersion = wfDef.version;
      const parsed = JSON.parse(wfDef.text) as WorkflowDefinitionModel;
      if (parsed.steps[0]) {
        firstStep = { id: parsed.steps[0].id, stepType: parsed.steps[0].stepType };
      }
    } catch {
      // keep fallback metadata
    }
    const run: WorkflowRunModel = {
      instanceId: 'wf-run-' + Math.random().toString(16).slice(2, 8),
      workflowId,
      workflowVersion: wfVersion,
      status: 'Runnable',
      parentEntityId,
      parentState,
      armedSeq,
      startedUtc: new Date().toISOString(),
      completedUtc: null,
      stepsTrace: [{ stepId: firstStep.id, stepType: firstStep.stepType, status: 'Running', durationMs: 95 }],
      data: { ...data },
    };
    this.runs.unshift(run);
    return { ...run };
  }

  async getCommand(id: string): Promise<CommandReceiptModel> {
    const found = this.commands.find((c) => c.commandId === id);
    if (!found) throw new Error(`Command "${id}" not found.`);
    const { fingerprint: _f, ...receipt } = found;
    return { ...receipt };
  }

  async listTrackedCommands(): Promise<CommandReceiptModel[]> {
    return this.commands.map(({ fingerprint: _f, ...receipt }) => ({ ...receipt }));
  }

  async getInstanceStatus(id: string): Promise<WorkflowRunModel> {
    const found = this.runs.find((r) => r.instanceId === id);
    if (!found) throw new Error(`Workflow instance "${id}" not found.`);
    return { ...found };
  }

  async listTrackedRuns(): Promise<WorkflowRunModel[]> {
    return this.runs.map((r) => ({ ...r }));
  }

  async launchDemoRun(workflowId: string): Promise<WorkflowRunModel> {
    return this.launchActivityRun(workflowId, null, null, null, {
      trigger: 'studio-manual',
      startedBy: 'user:satish',
    });
  }

  async completeDemoRun(
    instanceId: string,
    emittedEvent: string | null,
    status: 'Complete' | 'Terminated',
  ): Promise<void> {
    const run = this.runs.find((r) => r.instanceId === instanceId);
    if (!run) return;
    run.status = status;
    run.completedUtc = new Date().toISOString();
    run.stepsTrace?.forEach((s) => {
      if (s.status === 'Running') s.status = status;
    });
    if (emittedEvent) {
      run.data = { ...(run.data ?? {}), event: emittedEvent };
    }
    if (run.parentEntityId && emittedEvent) {
      const ent = this.entities.find((e) => e.id === run.parentEntityId);
      if (ent && ent.seq === run.armedSeq) {
        await this.dispatchToEntity(ent, emittedEvent, {}, 'svc:activity-spine');
      }
    }
  }
}
