import type {
  DiscoveryStepModel,
  OnErrorDefinitionModel,
  StepDefinitionModel,
  WorkflowDefinitionModel,
} from './models';
import { keyifyIdentifier } from './guided-statechart';

export type WorkflowFailurePresetId =
  | 'retry3'
  | 'retry1'
  | 'suspend'
  | 'terminate'
  | 'none'
  | 'custom';

export interface WorkflowFailurePresetOption {
  readonly id: Exclude<WorkflowFailurePresetId, 'custom'>;
  readonly label: string;
  readonly description: string;
  readonly onError?: OnErrorDefinitionModel;
}

export const WORKFLOW_FAILURE_PRESETS: readonly WorkflowFailurePresetOption[] = [
  {
    id: 'retry3',
    label: 'Retry 3 times (every 30s), then pause for review',
    description: 'Best default for external calls or transient network glitches.',
    onError: {
      behavior: 'retry',
      retryInterval: '00:00:30',
      maxRetries: 3,
      onExhausted: 'suspend',
    },
  },
  {
    id: 'retry1',
    label: 'Retry once (after 15s), then stop workflow',
    description: 'Quick single retry before failing the run.',
    onError: {
      behavior: 'retry',
      retryInterval: '00:00:15',
      maxRetries: 1,
      onExhausted: 'terminate',
    },
  },
  {
    id: 'suspend',
    label: 'Pause immediately for manual review',
    description: 'Suspends the run on the first error so an operator can inspect.',
    onError: {
      behavior: 'suspend',
    },
  },
  {
    id: 'terminate',
    label: 'Stop workflow immediately on error',
    description: 'Fails fast without retrying.',
    onError: {
      behavior: 'terminate',
    },
  },
  {
    id: 'none',
    label: 'Use engine default error handling',
    description: 'Omits explicit onError policy.',
  },
];

const CONTAINER_TYPES = new Set(['foreach', 'if', 'while', 'parallel', 'recur', 'schedule']);

export function isContainerStepType(stepType: string | undefined): boolean {
  return CONTAINER_TYPES.has((stepType ?? '').toLowerCase());
}

export function detectFailurePreset(
  onError: OnErrorDefinitionModel | undefined,
): WorkflowFailurePresetId {
  if (!onError) return 'none';
  if (onError.compensateWith) return 'custom';
  if (onError.behavior === 'suspend') return 'suspend';
  if (onError.behavior === 'terminate') return 'terminate';
  if (onError.behavior === 'retry') {
    if (
      onError.maxRetries === 3 &&
      onError.retryInterval === '00:00:30' &&
      (onError.onExhausted ?? 'suspend') === 'suspend'
    ) {
      return 'retry3';
    }
    if (
      onError.maxRetries === 1 &&
      onError.retryInterval === '00:00:15' &&
      onError.onExhausted === 'terminate'
    ) {
      return 'retry1';
    }
  }
  return 'custom';
}

export function applyFailurePreset(
  presetId: WorkflowFailurePresetId,
  existing?: OnErrorDefinitionModel,
): OnErrorDefinitionModel | undefined {
  if (presetId === 'custom') return existing;
  const preset = WORKFLOW_FAILURE_PRESETS.find((p) => p.id === presetId);
  return preset?.onError ? { ...preset.onError } : undefined;
}

export function describeCustomOnError(onError: OnErrorDefinitionModel | undefined): string {
  if (!onError) return 'Engine default';
  if (onError.behavior === 'retry') {
    const parts = [`Retry up to ${onError.maxRetries ?? '?'}×`];
    if (onError.retryInterval) parts.push(`every ${onError.retryInterval}`);
    if (onError.onExhausted) parts.push(`then ${onError.onExhausted}`);
    if (onError.compensateWith) parts.push(`compensate with "${onError.compensateWith}"`);
    return parts.join(', ');
  }
  if (onError.behavior === 'compensate') {
    return `Compensate with "${onError.compensateWith ?? '(unset)'}"`;
  }
  return onError.behavior;
}

export function describeContainerStep(step: StepDefinitionModel): string {
  const lower = step.stepType.toLowerCase();
  if (lower === 'parallel') {
    const count = step.branches?.length ?? 0;
    const total = (step.branches ?? []).reduce((acc, b) => acc + b.length, 0);
    return `Runs ${count} parallel branch(es) (${total} nested step(s)) and joins.`;
  }
  const bodyCount = step.do?.length ?? 0;
  if (lower === 'foreach') {
    return `Iterates over "${step.foreach || '$.items'}" (${bodyCount} body step(s)${step.runParallel ? ', parallel' : ''}).`;
  }
  if (lower === 'if') {
    return `Runs ${bodyCount} body step(s) when "${step.if || '$.condition'}" is true.`;
  }
  if (lower === 'while') {
    return `Repeats ${bodyCount} body step(s) while "${step.while || '$.keepGoing'}" is true.`;
  }
  if (lower === 'recur') {
    return `Repeats ${bodyCount} body step(s) every "${step.recur?.every || '00:01:00'}" until "${step.recur?.until || '$.done'}".`;
  }
  if (lower === 'schedule') {
    return `Schedules ${bodyCount} detached step(s) after "${step.schedule || '00:05:00'}".`;
  }
  return `Container step with ${bodyCount} nested step(s).`;
}

export function defaultPathsForStep(
  stepId: string,
  meta: DiscoveryStepModel | undefined,
): { inputPath?: string; outputPath?: string } {
  const key = keyifyIdentifier(stepId, 'step');
  const supportsInput = meta ? meta.capabilities.supportsInputPath : true;
  const supportsOutput = meta ? meta.capabilities.supportsOutputPath : true;
  return {
    ...(supportsInput ? { inputPath: `$.${key}Input` } : {}),
    ...(supportsOutput ? { outputPath: `$.${key}Output` } : {}),
  };
}

export function summarizeWorkflowPlainEnglish(
  def: WorkflowDefinitionModel,
  discoverySteps: readonly DiscoveryStepModel[],
): string[] {
  const stepMap = new Map(discoverySteps.map((s) => [s.logicalName.toLowerCase(), s]));
  const bullets: string[] = [];
  const emitted = def.metadata?.emittedEvents ?? [];

  bullets.push(
    emitted.length > 0
      ? `Runs as a Statechart Activity and reports outcome event(s): ${emitted.map((e) => e.event).join(', ')}.`
      : 'Runs as a standalone workflow (no Statechart outcome events declared).',
  );

  bullets.push(`Contains ${def.steps.length} top-level step(s), starting with "${def.steps[0]?.id ?? 'none'}".`);

  const branchingSteps = def.steps.filter((s) => s.outcomes && Object.keys(s.outcomes).length > 0);
  for (const s of branchingSteps) {
    const label = stepMap.get(s.stepType.toLowerCase())?.displayName ?? s.stepType;
    const routes = Object.entries(s.outcomes ?? {})
      .map(([k, v]) => `${k} → ${v}`)
      .join(', ');
    bullets.push(`Step "${s.id}" (${label}) branches on outcome: ${routes}.`);
  }

  const containerSteps = def.steps.filter((s) => isContainerStepType(s.stepType));
  if (containerSteps.length > 0) {
    bullets.push(
      `Includes ${containerSteps.length} advanced control-flow container(s) (${containerSteps.map((s) => s.id).join(', ')}) preserved from Visual/Raw mode.`,
    );
  }

  return bullets;
}
