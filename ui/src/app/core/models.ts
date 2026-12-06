export type ShokuninScope =
  | 'definitions:read'
  | 'definitions:publish'
  | 'entities:read'
  | 'entities:write'
  | 'commands:submit'
  | 'commands:read';

export type EditorViewMode = 'guided' | 'visual' | 'split' | 'raw' | 'diff';

export interface Point2D {
  x: number;
  y: number;
}

export type LayoutMap = Record<string, Point2D>;

// ---------- Statechart Models (Shokunin.Statecharts.Definition) ----------

export interface StatechartMetadataModel {
  displayName?: string;
  description?: string;
  category?: string;
  tags?: string[];
}

export interface DeadlineDefinitionModel {
  after: string;
  emit: string;
}

export interface TransitionDefinitionModel {
  when?: string;
  to: string;
}

export interface StateDefinitionModel {
  activity?: string;
  on: Record<string, TransitionDefinitionModel[]>;
  terminal?: boolean;
  deadline?: DeadlineDefinitionModel;
}

export interface JsonSchemaProperty {
  type?: string;
  enum?: string[];
  description?: string;
}

export interface DataSchemaModel {
  type?: string;
  properties?: Record<string, JsonSchemaProperty>;
  required?: string[];
  [key: string]: unknown;
}

export interface StatechartDefinitionModel {
  entityType: string;
  version: number;
  metadata?: StatechartMetadataModel;
  dataSchema?: DataSchemaModel;
  initial: string;
  states: Record<string, StateDefinitionModel>;
}

// ---------- Workflow Models (Shokunin.Workflows.Loading) ----------

export interface WorkflowEmittedEventModel {
  event: string;
  description?: string;
  payloadSchema?: Record<string, unknown>;
}

export interface WorkflowMetadataModel {
  displayName: string;
  description: string;
  category: string;
  tags?: string[];
  emittedEvents?: WorkflowEmittedEventModel[];
  inputSchema?: Record<string, unknown>;
  outputSchema?: Record<string, unknown>;
}

export interface OnErrorDefinitionModel {
  behavior: 'retry' | 'suspend' | 'compensate' | 'terminate' | string;
  retryInterval?: string;
  maxRetries?: number;
  compensateWith?: string;
  onExhausted?: 'suspend' | 'terminate' | 'compensate' | string;
}

export interface RecurDefinitionModel {
  every?: string;
  until?: string;
}

export interface WaitForDefinitionModel {
  event: string;
  key: string;
}

export interface PublishEventDefinitionModel {
  event: string;
  key: string;
  payload?: string;
}

export interface StepDefinitionModel {
  id: string;
  stepType: string;
  inputPath?: string;
  outputPath?: string;
  next?: string;
  outcomes?: Record<string, string>;
  outcomeFrom?: string;
  default?: string;
  onError?: OnErrorDefinitionModel;
  foreach?: string;
  do?: StepDefinitionModel[];
  runParallel?: boolean;
  if?: string;
  while?: string;
  branches?: StepDefinitionModel[][];
  delay?: string;
  schedule?: string;
  recur?: RecurDefinitionModel;
  waitFor?: WaitForDefinitionModel;
  publishEvent?: PublishEventDefinitionModel;
}

export interface WorkflowDefinitionModel {
  id: string;
  version: number;
  metadata: WorkflowMetadataModel;
  inputLanguage?: string;
  steps: StepDefinitionModel[];
}

// ---------- Discovery Models (/v1/discovery/*) ----------

export interface DiscoveryStepCapabilities {
  isContainer: boolean;
  allowsBodyWriteBack: boolean;
  supportsInputPath: boolean;
  supportsOutputPath: boolean;
  supportsNext: boolean;
  supportsOutcomes: boolean;
  supportsOnError: boolean;
}

export interface StepOutputEnumField {
  path: string;
  values: string[];
}

export interface DiscoveryStepModel {
  logicalName: string;
  kind: 'schemaStep' | 'customStep' | 'builtIn' | string;
  displayName: string;
  description: string;
  category: string;
  tags: string[];
  version?: string | null;
  icon?: string | null;
  deprecated: boolean;
  deprecationReason?: string | null;
  capabilities: DiscoveryStepCapabilities;
  inputSchema?: Record<string, unknown> | null;
  outputSchema?: Record<string, unknown> | null;
  configSchema?: Record<string, unknown> | null;
  outputEnumFields: StepOutputEnumField[];
  defaultOutcomePath?: string | null;
}

export interface DiscoveryWorkflowModel {
  id: string;
  catalogVersion?: number | null;
  definitionVersion: number;
  source: 'catalog' | 'code' | string;
  status: string;
  displayName: string;
  description: string;
  category: string;
  tags: string[];
  inputLanguage: string;
  emittedEvents: WorkflowEmittedEventModel[];
  referencedStepTypes: string[];
  missingStepTypes: string[];
  stepCount: number;
  createdUtc?: string | null;
}

export interface DiscoveryCapabilitiesModel {
  expressionLanguages: {
    default: string;
    supported: string[];
  };
  statechart: {
    guardLanguage: string;
    reservedEventPrefix: string;
    systemEvents: Array<{ event: string; description: string }>;
  };
}

// ---------- Catalog, Entity, Command & Run Records ----------

export interface DefinitionSummaryModel {
  id: string;
  version: number;
  kind: 'Statechart' | 'Workflow' | string;
  contentHash: string;
  status: 'Active' | 'Deprecated' | string;
  createdUtc: string;
  createdBy?: string | null;
}

export interface DefinitionDetailModel extends DefinitionSummaryModel {
  text: string;
}

export interface EntityTransitionModel {
  seq: number;
  from: string;
  event: string;
  guard?: string | null;
  to: string;
  by?: string | null;
  at: string;
}

export interface ChildTypeSummaryModel {
  total: number;
  active: number;
  byState: Record<string, number>;
  byStatus: Record<string, number>;
}

export interface ChildSummaryModel {
  total: number;
  active: number;
  byState: Record<string, number>;
  byStatus: Record<string, number>;
  byType: Record<string, ChildTypeSummaryModel>;
}

export interface EntityRecordModel {
  id: string;
  parentId?: string | null;
  entityType: string;
  definitionId: string;
  definitionVersion: number;
  state: string;
  status: 'InProgress' | 'WaitingOnHuman' | 'Completed' | 'Failed' | 'TimedOut' | string;
  seq: number;
  createdUtc?: string;
  closedAt?: string | null;
  data?: Record<string, unknown> | null;
}

export interface CommandReceiptModel {
  commandId: string;
  entityId: string;
  event: string;
  status: 'pending' | 'applied' | 'dropped_unhandled' | 'dropped_stale' | 'error' | string;
  detail?: string | null;
  createdUtc: string;
  resolvedUtc?: string | null;
}

export interface RunStepTraceModel {
  stepId: string;
  stepType: string;
  status: string;
  durationMs: number;
}

export interface WorkflowRunModel {
  instanceId: string;
  workflowId?: string;
  workflowVersion?: number;
  status: 'Runnable' | 'Complete' | 'Suspended' | 'Terminated' | string;
  parentEntityId?: string | null;
  parentState?: string | null;
  armedSeq?: number | null;
  startedUtc?: string;
  completedUtc?: string | null;
  stepsTrace?: RunStepTraceModel[];
  data?: Record<string, unknown> | null;
}

export interface StudioDiagnostic {
  severity: 'error' | 'warning';
  code: string;
  message: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  jsonPath?: (string | number)[];
}
