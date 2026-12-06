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
  StatechartDefinitionModel,
  WorkflowDefinitionModel,
  WorkflowRunModel,
} from '../app/core/models';
import { simulateStatechartEvent } from '../app/core/simulator';
import type { StudioBackend } from '../app/core/studio-backend';
import { simpleContentHash } from '../app/core/validators';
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
    inputSchema: {
      type: 'object',
      required: ['url', 'method'],
      properties: {
        url: { type: 'string', description: 'Target HTTP URL.' },
        method: { type: 'string', enum: ['GET', 'POST', 'PUT', 'DELETE'] },
        body: { type: 'object' },
      },
    },
    outputSchema: {
      type: 'object',
      properties: {
        statusCode: { type: 'integer' },
        body: { type: 'object' },
      },
    },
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
    inputSchema: {
      type: 'object',
      required: ['branch'],
      properties: {
        branch: { type: 'string' },
        commitSha: { type: 'string' },
      },
    },
    outputSchema: {
      type: 'object',
      properties: {
        verdict: { type: 'string', enum: ['passed', 'flaky', 'failed'] },
        durationMs: { type: 'integer' },
      },
    },
    outputEnumFields: [{ path: '$.ci.verdict', values: ['passed', 'flaky', 'failed'] }],
    defaultOutcomePath: '$.ci.verdict',
  },
  {
    logicalName: 'run-regression-check',
    kind: 'schemaStep',
    displayName: 'Run Regression Check',
    description: 'Verifies a bug fix against regression tests and returns verdict enum (verified, reopen, failed).',
    category: 'Domain',
    tags: ['qa', 'regression'],
    version: '1.0.0',
    icon: 'shield',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: true, supportsOutputPath: true, supportsNext: true, supportsOutcomes: true, supportsOnError: true },
    outputEnumFields: [{ path: '$.check.verdict', values: ['verified', 'reopen', 'failed'] }],
    defaultOutcomePath: '$.check.verdict',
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
  {
    logicalName: 'audit-checkpoint',
    kind: 'customStep',
    displayName: 'Audit Checkpoint',
    description: 'Host-registered StepBody recording an immutable compliance checkpoint without JSONPath data binding.',
    category: 'Compliance',
    tags: ['audit', 'custom'],
    version: '1.0.0',
    icon: 'shield',
    deprecated: false,
    capabilities: { isContainer: false, allowsBodyWriteBack: false, supportsInputPath: false, supportsOutputPath: false, supportsNext: true, supportsOutcomes: false, supportsOnError: true },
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

const ALL_STATUS_KEYS = ['inProgress', 'waitingOnHuman', 'completed', 'failed', 'timedOut'] as const;

function statusToCamel(status: string): string {
  return status ? status.charAt(0).toLowerCase() + status.slice(1) : 'waitingOnHuman';
}

function createZeroStatusCounts(): Record<string, number> {
  const map: Record<string, number> = {};
  for (const key of ALL_STATUS_KEYS) {
    map[key] = 0;
  }
  return map;
}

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
    const applicationSc: StatechartDefinitionModel = {
      entityType: 'application',
      version: 1,
      metadata: {
        displayName: 'Application',
        description: 'Top-level application statechart that reacts to child module states and guards deployment on healthy modules.',
        category: 'Hierarchy Example',
        tags: ['hierarchy', 'root', 'rollup'],
      },
      dataSchema: {
        type: 'object',
        properties: {
          name: { type: 'string' },
        },
        required: ['name'],
      },
      initial: 'idle',
      states: {
        idle: {
          on: {
            'child.changed': [
              { when: 'children.byType.module.byState.degraded > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.byType.module.byState.building > `0`', to: 'building' },
              {
                when: 'children.byType.module.total > `0` && (children.byType.module.byState.ready > `0` || children.byType.module.byState.released > `0`) && (children.byType.module.byState.building || `0`) == `0` && (children.byType.module.byState.degraded || `0`) == `0`',
                to: 'ready',
              },
            ],
          },
        },
        building: {
          on: {
            'child.changed': [
              { when: 'children.byType.module.byState.degraded > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              {
                when: '(children.byType.module.byState.building || `0`) == `0` && (children.byType.module.byState.ready > `0` || children.byType.module.byState.released > `0`)',
                to: 'ready',
              },
              { when: '(children.byType.module.byState.building || `0`) == `0`', to: 'idle' },
            ],
          },
        },
        degraded: {
          on: {
            'child.changed': [
              {
                when: '(children.byType.module.byState.degraded || `0`) == `0` && children.byStatus.failed == `0` && children.byType.module.byState.building > `0`',
                to: 'building',
              },
              {
                when: '(children.byType.module.byState.degraded || `0`) == `0` && children.byStatus.failed == `0` && (children.byType.module.byState.ready > `0` || children.byType.module.byState.released > `0`)',
                to: 'ready',
              },
              {
                when: '(children.byType.module.byState.degraded || `0`) == `0` && children.byStatus.failed == `0`',
                to: 'idle',
              },
            ],
          },
        },
        ready: {
          on: {
            'child.changed': [
              { when: 'children.byType.module.byState.degraded > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.byType.module.byState.building > `0`', to: 'building' },
            ],
            'app.deploy': [
              {
                when: '(children.byType.module.byState.degraded || `0`) == `0` && (children.byType.module.byState.building || `0`) == `0`',
                to: 'deployed',
              },
            ],
          },
        },
        deployed: {
          on: {
            'child.changed': [
              { when: 'children.byType.module.byState.degraded > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.byType.module.byState.building > `0`', to: 'building' },
            ],
          },
        },
      },
    };

    const moduleSc: StatechartDefinitionModel = {
      entityType: 'module',
      version: 1,
      metadata: {
        displayName: 'Module',
        description: 'Perpetual module container that reacts to child feature and bug state changes and trickles its status up to its parent application.',
        category: 'Hierarchy Example',
        tags: ['hierarchy', 'parent', 'child'],
      },
      dataSchema: {
        type: 'object',
        properties: {
          name: { type: 'string' },
        },
        required: ['name'],
      },
      initial: 'idle',
      states: {
        idle: {
          on: {
            'child.changed': [
              { when: 'children.byType.bug.active > `0` || children.byType.feature.byState.blocked > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.byType.feature.byState.building > `0` || children.byType.feature.byState.verified > `0`', to: 'building' },
              { when: 'children.total > `0` && children.active == `0`', to: 'ready' },
            ],
          },
        },
        building: {
          on: {
            'child.changed': [
              { when: 'children.byType.bug.active > `0` || children.byType.feature.byState.blocked > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.total > `0` && children.active == `0`', to: 'ready' },
              { when: '(children.byType.feature.byState.building || `0`) == `0` && (children.byType.feature.byState.verified || `0`) == `0`', to: 'idle' },
            ],
          },
        },
        degraded: {
          on: {
            'child.changed': [
              {
                when: '(children.byType.bug.active || `0`) == `0` && (children.byType.feature.byState.blocked || `0`) == `0` && children.byStatus.failed == `0` && (children.byType.feature.byState.building > `0` || children.byType.feature.byState.verified > `0`)',
                to: 'building',
              },
              {
                when: '(children.byType.bug.active || `0`) == `0` && (children.byType.feature.byState.blocked || `0`) == `0` && children.byStatus.failed == `0` && children.total > `0` && children.active == `0`',
                to: 'ready',
              },
              {
                when: '(children.byType.bug.active || `0`) == `0` && (children.byType.feature.byState.blocked || `0`) == `0` && children.byStatus.failed == `0`',
                to: 'idle',
              },
            ],
          },
        },
        ready: {
          on: {
            'child.changed': [
              { when: 'children.byType.bug.active > `0` || children.byType.feature.byState.blocked > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.byType.feature.byState.building > `0` || children.byType.feature.byState.verified > `0`', to: 'building' },
            ],
            'module.release': [
              { when: '(children.byType.bug.active || `0`) == `0` && (children.byType.feature.byState.blocked || `0`) == `0`', to: 'released' },
            ],
          },
        },
        released: {
          on: {
            'child.changed': [
              { when: 'children.byType.bug.active > `0` || children.byType.feature.byState.blocked > `0` || children.byStatus.failed > `0`', to: 'degraded' },
              { when: 'children.byType.feature.byState.building > `0` || children.byType.feature.byState.verified > `0`', to: 'building' },
            ],
          },
        },
      },
    };

    const featureSc: StatechartDefinitionModel = {
      entityType: 'feature',
      version: 1,
      metadata: {
        displayName: 'Feature',
        description: 'Tracks a feature under a module from backlog through CI build, verification, and completion.',
        category: 'Hierarchy Example',
        tags: ['hierarchy', 'child', 'ci'],
      },
      dataSchema: {
        type: 'object',
        properties: {
          title: { type: 'string' },
          branch: { type: 'string' },
          expedite: { type: 'boolean' },
        },
        required: ['title'],
      },
      initial: 'backlog',
      states: {
        backlog: {
          on: {
            'build.start': [{ to: 'building' }],
          },
        },
        building: {
          activity: 'run-ci-pipeline',
          deadline: { after: 'PT30M', emit: 'build.failed' },
          on: {
            'build.passed': [{ to: 'verified' }],
            'build.failed': [{ to: 'blocked' }],
            'activity.failed': [{ to: 'blocked' }],
          },
        },
        blocked: {
          on: {
            'build.retry': [{ to: 'building' }],
          },
        },
        verified: {
          on: {
            'feature.complete': [{ to: 'done' }],
            'build.failed': [{ to: 'blocked' }],
          },
        },
        done: { terminal: true, on: {} },
      },
    };

    const bugSc: StatechartDefinitionModel = {
      entityType: 'bug',
      version: 1,
      metadata: {
        displayName: 'Bug',
        description: 'Tracks a defect under a module from open through fixing and regression verification to closed.',
        category: 'Hierarchy Example',
        tags: ['hierarchy', 'child', 'qa'],
      },
      dataSchema: {
        type: 'object',
        properties: {
          title: { type: 'string' },
          severity: { type: 'string', enum: ['low', 'medium', 'high', 'critical'] },
        },
        required: ['title'],
      },
      initial: 'open',
      states: {
        open: {
          on: {
            'fix.start': [{ to: 'fixing' }],
          },
        },
        fixing: {
          activity: 'verify-bug-fix',
          on: {
            'fix.verified': [{ to: 'closed' }],
            'fix.reopen': [{ to: 'open' }],
            'activity.failed': [{ to: 'open' }],
          },
        },
        closed: { terminal: true, on: {} },
      },
    };

    const ciWf: WorkflowDefinitionModel = {
      id: 'run-ci-pipeline',
      version: 1,
      inputLanguage: 'jsonpath',
      metadata: {
        displayName: 'Run CI Pipeline',
        description: 'Runs CI suite for a feature build, delays on flaky runs, and emits build.passed or build.failed.',
        category: 'Engineering',
        tags: ['ci', 'activity'],
        emittedEvents: [
          { event: 'build.passed', description: 'CI checks passed.' },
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
          outcomes: { passed: 'emit-passed', flaky: 'cooldown-delay', failed: 'emit-failed' },
          default: 'emit-failed',
          onError: { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'terminate' },
        },
        { id: 'cooldown-delay', stepType: 'delay', delay: '00:02:00', next: 'expedite-gate' },
        {
          id: 'expedite-gate',
          stepType: 'if',
          if: '$.feature.expedite',
          do: [{ id: 'ping-oncall', stepType: 'send-notification', inputPath: '$.feature' }],
          next: 'emit-passed',
        },
        { id: 'emit-passed', stepType: 'emit-activity-event', inputPath: '$.ci', outputPath: '$', onError: { behavior: 'terminate' } },
        { id: 'emit-failed', stepType: 'emit-activity-event', inputPath: '$.ci', outputPath: '$', onError: { behavior: 'terminate' } },
      ],
    };

    const verifyBugWf: WorkflowDefinitionModel = {
      id: 'verify-bug-fix',
      version: 1,
      inputLanguage: 'jmespath',
      metadata: {
        displayName: 'Verify Bug Fix',
        description: 'Runs regression check, notifies module owners in parallel, and waits for QA acknowledgement.',
        category: 'Engineering',
        tags: ['qa', 'foreach', 'waitFor'],
        emittedEvents: [
          { event: 'fix.verified', description: 'Regression suite passed and QA verified the fix.' },
          { event: 'fix.reopen', description: 'Regression check failed; bug reopened.' },
        ],
      },
      steps: [
        {
          id: 'regression-check',
          stepType: 'run-regression-check',
          inputPath: 'bug',
          outputPath: '$.check',
          outcomeFrom: 'check.verdict',
          outcomes: { verified: 'notify-owners', reopen: 'emit-outcome', failed: 'emit-outcome' },
          onError: { behavior: 'retry', retryInterval: '00:00:15', maxRetries: 2, onExhausted: 'terminate' },
        },
        {
          id: 'notify-owners',
          stepType: 'foreach',
          foreach: 'bug.watchers',
          runParallel: true,
          do: [{ id: 'send-alert', stepType: 'send-notification', inputPath: 'watcher' }],
          next: 'wait-qa-ack',
        },
        {
          id: 'wait-qa-ack',
          stepType: 'waitFor',
          waitFor: { event: 'qa.fix_ack', key: '$.bug.id' },
          outputPath: '$.ack',
          next: 'emit-outcome',
        },
        { id: 'emit-outcome', stepType: 'emit-activity-event', inputPath: 'check', outputPath: '$', onError: { behavior: 'terminate' } },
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

    addDef('application', 1, 'Statechart', applicationSc);
    addDef('module', 1, 'Statechart', moduleSc);
    addDef('feature', 1, 'Statechart', featureSc);
    addDef('bug', 1, 'Statechart', bugSc);
    addDef('run-ci-pipeline', 1, 'Workflow', ciWf);
    addDef('verify-bug-fix', 1, 'Workflow', verifyBugWf);

    this.entities.push(
      {
        id: 'app-core',
        parentId: null,
        entityType: 'application',
        definitionId: 'application',
        definitionVersion: 1,
        state: 'degraded',
        status: 'WaitingOnHuman',
        seq: 3,
        createdUtc: '2026-12-04T09:00:00Z',
        closedAt: null,
        data: { name: 'Core Platform' },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'idle', by: 'user:satish', at: '2026-12-04T09:00:00Z' },
          { seq: 2, from: 'idle', event: 'child.changed', guard: 'children.byType.module.byState.building > `0`', to: 'building', by: 'system:child-rollup', at: '2026-12-04T12:18:22Z' },
          { seq: 3, from: 'building', event: 'child.changed', guard: 'children.byType.module.byState.degraded > `0` || children.byStatus.failed > `0`', to: 'degraded', by: 'system:child-rollup', at: '2026-12-04T12:25:01Z' },
        ],
      },
      {
        id: 'mod-auth',
        parentId: 'app-core',
        entityType: 'module',
        definitionId: 'module',
        definitionVersion: 1,
        state: 'degraded',
        status: 'WaitingOnHuman',
        seq: 3,
        createdUtc: '2026-12-04T09:05:00Z',
        closedAt: null,
        data: { name: 'Authentication' },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'idle', by: 'user:satish', at: '2026-12-04T09:05:00Z' },
          { seq: 2, from: 'idle', event: 'child.changed', guard: 'children.byType.feature.byState.building > `0` || children.byType.feature.byState.verified > `0`', to: 'building', by: 'system:child-rollup', at: '2026-12-04T12:18:22Z' },
          { seq: 3, from: 'building', event: 'child.changed', guard: 'children.byType.bug.active > `0` || children.byType.feature.byState.blocked > `0` || children.byStatus.failed > `0`', to: 'degraded', by: 'system:child-rollup', at: '2026-12-04T12:25:00Z' },
        ],
      },
      {
        id: 'mod-billing',
        parentId: 'app-core',
        entityType: 'module',
        definitionId: 'module',
        definitionVersion: 1,
        state: 'ready',
        status: 'WaitingOnHuman',
        seq: 3,
        createdUtc: '2026-12-04T09:10:00Z',
        closedAt: null,
        data: { name: 'Billing' },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'idle', by: 'user:satish', at: '2026-12-04T09:10:00Z' },
          { seq: 2, from: 'idle', event: 'child.changed', guard: 'children.byType.feature.byState.building > `0` || children.byType.feature.byState.verified > `0`', to: 'building', by: 'system:child-rollup', at: '2026-12-04T10:12:00Z' },
          { seq: 3, from: 'building', event: 'child.changed', guard: 'children.total > `0` && children.active == `0`', to: 'ready', by: 'system:child-rollup', at: '2026-12-04T11:30:00Z' },
        ],
      },
      {
        id: 'feat-sso',
        parentId: 'mod-auth',
        entityType: 'feature',
        definitionId: 'feature',
        definitionVersion: 1,
        state: 'building',
        status: 'InProgress',
        seq: 2,
        createdUtc: '2026-12-04T12:15:00Z',
        closedAt: null,
        data: { title: 'SSO Login', branch: 'feat/sso-login', expedite: true },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'backlog', by: 'user:satish', at: '2026-12-04T12:15:00Z' },
          { seq: 2, from: 'backlog', event: 'build.start', guard: null, to: 'building', by: 'user:satish', at: '2026-12-04T12:18:22Z' },
        ],
      },
      {
        id: 'bug-token-leak',
        parentId: 'mod-auth',
        entityType: 'bug',
        definitionId: 'bug',
        definitionVersion: 1,
        state: 'open',
        status: 'WaitingOnHuman',
        seq: 1,
        createdUtc: '2026-12-04T12:25:00Z',
        closedAt: null,
        data: { title: 'Refresh token leak on logout', severity: 'high' },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'open', by: 'user:satish', at: '2026-12-04T12:25:00Z' },
        ],
      },
      {
        id: 'feat-invoices',
        parentId: 'mod-billing',
        entityType: 'feature',
        definitionId: 'feature',
        definitionVersion: 1,
        state: 'done',
        status: 'Completed',
        seq: 4,
        createdUtc: '2026-12-04T10:10:00Z',
        closedAt: '2026-12-04T11:30:00Z',
        data: { title: 'PDF Invoice Export', branch: 'feat/pdf-invoices', expedite: false },
        transitions: [
          { seq: 1, from: '(created)', event: '(init)', guard: null, to: 'backlog', by: 'user:satish', at: '2026-12-04T10:10:00Z' },
          { seq: 2, from: 'backlog', event: 'build.start', guard: null, to: 'building', by: 'user:satish', at: '2026-12-04T10:12:00Z' },
          { seq: 3, from: 'building', event: 'build.passed', guard: null, to: 'verified', by: 'svc:activity-spine', at: '2026-12-04T11:15:00Z' },
          { seq: 4, from: 'verified', event: 'feature.complete', guard: null, to: 'done', by: 'user:satish', at: '2026-12-04T11:30:00Z' },
        ],
      },
    );

    this.runs.push(
      {
        instanceId: 'wf-run-7091a',
        workflowId: 'run-ci-pipeline',
        workflowVersion: 1,
        status: 'Runnable',
        parentEntityId: 'feat-sso',
        parentState: 'building',
        armedSeq: 2,
        startedUtc: '2026-12-04T12:18:23Z',
        completedUtc: null,
        stepsTrace: [{ stepId: 'execute-ci', stepType: 'run-ci-suite', status: 'Running', durationMs: 4210 }],
        data: { feature: { title: 'SSO Login', branch: 'feat/sso-login' }, ci: { verdict: null } },
      },
      {
        instanceId: 'wf-run-6940c',
        workflowId: 'run-ci-pipeline',
        workflowVersion: 1,
        status: 'Complete',
        parentEntityId: 'feat-invoices',
        parentState: 'building',
        armedSeq: 2,
        startedUtc: '2026-12-04T10:12:01Z',
        completedUtc: '2026-12-04T11:15:00Z',
        stepsTrace: [
          { stepId: 'execute-ci', stepType: 'run-ci-suite', status: 'Complete', durationMs: 6200 },
          { stepId: 'emit-passed', stepType: 'emit-activity-event', status: 'Complete', durationMs: 35 },
        ],
        data: { feature: { title: 'PDF Invoice Export', branch: 'feat/pdf-invoices' }, ci: { verdict: 'passed' }, event: 'build.passed' },
      },
    );

    this.commands.push({
      commandId: 'cmd-7c210b',
      entityId: 'feat-sso',
      event: 'build.start',
      status: 'applied',
      detail: 'Transitioned backlog → building (seq 2); launched activity run-ci-pipeline; propagated child.changed to mod-auth → app-core.',
      createdUtc: '2026-12-04T12:18:22Z',
      resolvedUtc: '2026-12-04T12:18:22Z',
      fingerprint: simpleContentHash(JSON.stringify(['feat-sso', 'build.start', {}])),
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
          { event: 'child.changed', description: 'Emitted to a parent entity when a direct child is created or commits a state/status change.' },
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
    parentId?: string;
    rootOnly?: boolean;
    filter?: string;
    sort?: string;
    order?: string;
  }): Promise<EntityRecordModel[]> {
    const out = this.entities.filter((e) => {
      if (query?.type && e.entityType !== query.type) return false;
      if (query?.state && e.state !== query.state) return false;
      if (query?.status && e.status !== query.status) return false;
      if (query?.parentId && e.parentId !== query.parentId) return false;
      if (query?.rootOnly && e.parentId != null) return false;
      if (query?.filter) {
        const q = query.filter.toLowerCase();
        const hay = `${e.id} ${e.parentId ?? ''} ${e.entityType} ${e.state} ${JSON.stringify(e.data ?? {})}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });
    if (query?.sort === 'id') {
      out.sort((a, b) => (query.order === 'desc' ? b.id.localeCompare(a.id) : a.id.localeCompare(b.id)));
    } else {
      // Keep tree order readable: roots first, then children grouped by creation time.
      out.sort((a, b) => (a.createdUtc ?? '').localeCompare(b.createdUtc ?? ''));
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
    parentId?: string | null;
    data: Record<string, unknown>;
  }): Promise<EntityRecordModel> {
    if (this.entities.some((e) => e.id === req.id)) {
      throw new Error(`409 Conflict: Entity "${req.id}" already exists.`);
    }
    const parentId = req.parentId?.trim() || null;
    if (parentId) {
      if (parentId === req.id) {
        throw new Error(`400 Bad Request: Entity "${req.id}" cannot be its own parent.`);
      }
      if (!this.entities.some((e) => e.id === parentId)) {
        throw new Error(`404 Not Found: Parent entity "${parentId}" not found.`);
      }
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
      parentId,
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
    this.entities.push(row);

    if (parentId) {
      await this.propagateToParent(parentId);
    }

    const { transitions: _t, ...summary } = row;
    return summary;
  }

  async getEntityTransitions(id: string): Promise<EntityTransitionModel[]> {
    const found = this.entities.find((e) => e.id === id);
    if (!found) throw new Error(`Entity "${id}" not found.`);
    return found.transitions.map((t) => ({ ...t }));
  }

  async getEntityChildrenSummary(id: string): Promise<ChildSummaryModel> {
    if (!this.entities.some((e) => e.id === id)) {
      throw new Error(`404 Not Found: Entity "${id}" not found.`);
    }
    return this.computeChildSummary(id);
  }

  private computeChildSummary(parentId: string): ChildSummaryModel {
    const direct = this.entities.filter((e) => e.parentId === parentId);
    const byState: Record<string, number> = {};
    const byStatus = createZeroStatusCounts();
    const byType: ChildSummaryModel['byType'] = {};
    let active = 0;

    for (const child of direct) {
      const statusKey = statusToCamel(child.status);
      const isActive = child.status === 'InProgress' || child.status === 'WaitingOnHuman';
      if (isActive) active += 1;

      byState[child.state] = (byState[child.state] ?? 0) + 1;
      byStatus[statusKey] = (byStatus[statusKey] ?? 0) + 1;

      if (!byType[child.entityType]) {
        byType[child.entityType] = {
          total: 0,
          active: 0,
          byState: {},
          byStatus: createZeroStatusCounts(),
        };
      }
      const typeAcc = byType[child.entityType];
      typeAcc.total += 1;
      if (isActive) typeAcc.active += 1;
      typeAcc.byState[child.state] = (typeAcc.byState[child.state] ?? 0) + 1;
      typeAcc.byStatus[statusKey] = (typeAcc.byStatus[statusKey] ?? 0) + 1;
    }

    return {
      total: direct.length,
      active,
      byState,
      byStatus,
      byType,
    };
  }

  async submitCommand(
    entityId: string,
    req: { commandId: string; event: string; payload?: Record<string, unknown> },
  ): Promise<CommandReceiptModel> {
    if (req.event.startsWith('activity.')) {
      throw new Error('400 Bad Request: Event types starting with "activity." are reserved (Rule C30).');
    }
    if (req.event.startsWith('child.')) {
      throw new Error('400 Bad Request: Event types starting with "child." are reserved for hierarchy propagation.');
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
    const children = this.computeChildSummary(ent.id);
    const sim = simulateStatechartEvent(sc, ent.state, merged, event, children);

    if (sim.status === 'dropped_unhandled') {
      if (event === 'activity.failed') {
        ent.status = 'Failed';
        ent.closedAt = new Date().toISOString();
        if (ent.parentId) {
          await this.propagateToParent(ent.parentId);
        }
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

    if (ent.parentId) {
      const cascaded = await this.propagateToParent(ent.parentId);
      if (cascaded.length > 0) {
        detail += ` Propagated child.changed → ${cascaded.join(' → ')}.`;
      }
    }

    return { status: 'applied', detail };
  }

  private async propagateToParent(parentId: string): Promise<string[]> {
    const parent = this.entities.find((e) => e.id === parentId);
    if (!parent) return [];

    const defRecord = await this.getDefinitionVersion(parent.definitionId, parent.definitionVersion);
    const sc = JSON.parse(defRecord.text) as StatechartDefinitionModel;
    const handlesChildChanged = Object.values(sc.states).some((s) => Boolean(s.on?.['child.changed']));
    if (!handlesChildChanged) return [];

    const beforeState = parent.state;
    const res = await this.dispatchToEntity(parent, 'child.changed', {}, 'system:child-rollup');
    if (res.status !== 'applied' || parent.state === beforeState) {
      return [];
    }
    return [`${parent.id} (${parent.state})`];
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
