import { findNodeAtLocation, parseTree, type Node as JsonNode } from 'jsonc-parser';
import type {
  DiscoveryStepModel,
  StatechartDefinitionModel,
  StepDefinitionModel,
  StudioDiagnostic,
  WorkflowDefinitionModel,
} from './models';

const SIMPLE_JSONPATH_RE = /^\$(\.[a-zA-Z_][a-zA-Z0-9_]*)*$/;
const SIDE_EFFECT_ONLY_CONTAINERS = new Set(['foreach', 'parallel', 'recur', 'schedule']);
const GUARD_KEYWORDS = new Set(['true', 'false', 'null', 'and', 'or', 'not']);

interface LineIndex {
  starts: number[];
}

function buildLineIndex(text: string): LineIndex {
  const starts = [0];
  for (let i = 0; i < text.length; i++) {
    if (text.charCodeAt(i) === 10) {
      starts.push(i + 1);
    }
  }
  return { starts };
}

function offsetToLineCol(index: LineIndex, offset: number): { line: number; col: number } {
  let lo = 0;
  let hi = index.starts.length - 1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (index.starts[mid] <= offset) {
      lo = mid + 1;
    } else {
      hi = mid - 1;
    }
  }
  const lineIdx = Math.max(0, hi);
  return { line: lineIdx + 1, col: offset - index.starts[lineIdx] + 1 };
}

function rangeForPath(
  root: JsonNode | undefined,
  lineIdx: LineIndex,
  path: (string | number)[],
): { startLine: number; startColumn: number; endLine: number; endColumn: number } {
  if (!root) {
    return { startLine: 1, startColumn: 1, endLine: 1, endColumn: 2 };
  }
  const node = findNodeAtLocation(root, path) ?? root;
  const start = offsetToLineCol(lineIdx, node.offset);
  const end = offsetToLineCol(lineIdx, node.offset + Math.max(1, node.length));
  return {
    startLine: start.line,
    startColumn: start.col,
    endLine: end.line,
    endColumn: Math.max(start.col + 1, end.col),
  };
}

export function validateResourceId(id: string): string | null {
  const trimmed = (id ?? '').trim();
  if (!trimmed) {
    return 'ID is required (Rule C12).';
  }
  if (trimmed.length > 200) {
    return 'ID must be at most 200 characters (Rule C12).';
  }
  if (trimmed.includes('/')) {
    return 'ID may not contain "/" (Rule C12).';
  }
  return null;
}

export function simpleContentHash(text: string): string {
  let hash = 2166136261;
  for (let i = 0; i < text.length; i++) {
    hash ^= text.charCodeAt(i);
    hash = Math.imul(hash, 16777619);
  }
  return ('00000000' + (hash >>> 0).toString(16)).slice(-8);
}

export interface StatechartValidationOptions {
  knownWorkflowIds?: ReadonlySet<string>;
}

/**
 * Validates a StatechartDefinition against Shokunin engine rules (C16, C17, C22, C32)
 * and resolves exact JSON AST line/column ranges for Monaco markers.
 */
export function validateStatechart(
  def: StatechartDefinitionModel,
  rawJson: string,
  options: StatechartValidationOptions = {},
): StudioDiagnostic[] {
  const diagnostics: StudioDiagnostic[] = [];
  const root = rawJson ? parseTree(rawJson) : undefined;
  const lineIdx = buildLineIndex(rawJson || '');

  const push = (
    severity: 'error' | 'warning',
    code: string,
    message: string,
    path: (string | number)[],
  ) => {
    const r = rangeForPath(root, lineIdx, path);
    diagnostics.push({ severity, code, message, ...r, jsonPath: path });
  };

  if (!def.entityType || !def.entityType.trim()) {
    push('error', 'C16', 'entityType must be a non-empty string.', ['entityType']);
  }

  const stateNames = Object.keys(def.states ?? {});
  if (stateNames.length === 0) {
    push('error', 'C16', 'Statechart must declare at least one state.', ['states']);
    return diagnostics;
  }

  if (!def.initial || !def.states[def.initial]) {
    push('error', 'C16', `Initial state "${def.initial ?? ''}" does not exist in states.`, ['initial']);
  } else if (def.states[def.initial]?.activity) {
    push(
      'error',
      'C22',
      `Initial state "${def.initial}" cannot declare an activity (creating an entity does not launch one).`,
      ['states', def.initial, 'activity'],
    );
  }

  const schemaProps = def.dataSchema?.properties ? new Set(Object.keys(def.dataSchema.properties)) : null;

  for (const [stateName, stateDef] of Object.entries(def.states)) {
    if (stateDef.activity && options.knownWorkflowIds && !options.knownWorkflowIds.has(stateDef.activity)) {
      push(
        'warning',
        'DISC',
        `State "${stateName}" references activity "${stateDef.activity}" not found in discovered workflows.`,
        ['states', stateName, 'activity'],
      );
    }

    if (stateDef.deadline) {
      if (!stateDef.deadline.after?.trim() || !stateDef.deadline.emit?.trim()) {
        push(
          'error',
          'C32',
          `State "${stateName}" deadline requires both "after" and "emit".`,
          ['states', stateName, 'deadline'],
        );
      } else if (!stateDef.on?.[stateDef.deadline.emit]) {
        push(
          'warning',
          'C32',
          `State "${stateName}" deadline emits "${stateDef.deadline.emit}" with no handler in "on" (will silently drop).`,
          ['states', stateName, 'deadline', 'emit'],
        );
      }
    }

    for (const [eventName, transitions] of Object.entries(stateDef.on ?? {})) {
      transitions.forEach((tr, idx) => {
        if (!tr.to || !def.states[tr.to]) {
          push(
            'error',
            'C16',
            `Transition "${stateName}" --[${eventName}]--> "${tr.to ?? ''}" targets an unknown state.`,
            ['states', stateName, 'on', eventName, idx, 'to'],
          );
        }

        if (tr.when && schemaProps) {
          // Strip quoted string literals, backtick literals, and top-level `children.*` rollup paths
          // before checking entity data field references (mirrors engine GuardPathScanner).
          const stripped = tr.when
            .replace(/'[^']*'/g, ' ')
            .replace(/"[^"]*"/g, ' ')
            .replace(/`[^`]*`/g, ' ')
            .replace(/\bchildren(?:\.[a-zA-Z_][a-zA-Z0-9_]*)*\b/g, ' ');
          const paths = stripped.match(/\b[a-zA-Z_][a-zA-Z0-9_]*(?:\.[a-zA-Z_][a-zA-Z0-9_]*)*\b/g) ?? [];
          for (const rawPath of paths) {
            const parts = rawPath.split('.');
            const field = parts[0] === 'data' && parts.length > 1 ? parts[1] : parts[0];
            if (!GUARD_KEYWORDS.has(field) && field !== 'data' && !schemaProps.has(field)) {
              push(
                'error',
                'C17',
                `Guard "${tr.when}" on "${stateName}.${eventName}" references undeclared schema field "${field}".`,
                ['states', stateName, 'on', eventName, idx, 'when'],
              );
            }
          }
        }
      });
    }
  }

  return diagnostics;
}

export interface WorkflowValidationOptions {
  knownSteps?: readonly DiscoveryStepModel[];
  supportedLanguages?: readonly string[];
}

/**
 * Validates a ShokuninDefinition workflow against engine rules (C1-C13)
 * and resolves exact JSON AST line/column ranges for Monaco markers.
 */
export function validateWorkflow(
  def: WorkflowDefinitionModel,
  rawJson: string,
  options: WorkflowValidationOptions = {},
): StudioDiagnostic[] {
  const diagnostics: StudioDiagnostic[] = [];
  const root = rawJson ? parseTree(rawJson) : undefined;
  const lineIdx = buildLineIndex(rawJson || '');
  const stepsByName = new Map<string, DiscoveryStepModel>();
  for (const s of options.knownSteps ?? []) {
    stepsByName.set(s.logicalName.toLowerCase(), s);
  }

  const push = (
    severity: 'error' | 'warning',
    code: string,
    message: string,
    path: (string | number)[],
  ) => {
    const r = rangeForPath(root, lineIdx, path);
    diagnostics.push({ severity, code, message, ...r, jsonPath: path });
  };

  if (!def.id || !def.id.trim()) {
    push('error', 'C1', 'Workflow id must be non-empty.', ['id']);
  }

  if (!def.metadata?.displayName?.trim() || !def.metadata?.description?.trim() || !def.metadata?.category?.trim()) {
    push('error', 'META', 'Workflow metadata requires displayName, description, and category.', ['metadata']);
  }

  if (
    def.inputLanguage &&
    options.supportedLanguages?.length &&
    !options.supportedLanguages.includes(def.inputLanguage.toLowerCase())
  ) {
    push(
      'error',
      'C1',
      `Unknown inputLanguage "${def.inputLanguage}". Supported: ${options.supportedLanguages.join(', ')}.`,
      ['inputLanguage'],
    );
  }

  if (!Array.isArray(def.steps) || def.steps.length === 0) {
    push('error', 'C1', 'Workflow must contain at least one step.', ['steps']);
    return diagnostics;
  }

  const allStepIds = new Set<string>();
  const topLevelIds = new Set(def.steps.map((s) => s.id));

  const checkStep = (step: StepDefinitionModel, path: (string | number)[], parentContainer?: string) => {
    if (!step.id || !step.id.trim()) {
      push('error', 'C1', 'Step id must be non-empty.', [...path, 'id']);
    } else if (allStepIds.has(step.id)) {
      push('error', 'C1', `Duplicate step id "${step.id}". Step ids must be unique across the whole workflow.`, [
        ...path,
        'id',
      ]);
    } else {
      allStepIds.add(step.id);
    }

    const meta = stepsByName.get((step.stepType ?? '').toLowerCase());
    if (stepsByName.size > 0 && !meta) {
      push('error', 'C10', `Step "${step.id}" uses unregistered stepType "${step.stepType}".`, [...path, 'stepType']);
    }

    const hasOutcomes = !!step.outcomes && Object.keys(step.outcomes).length > 0;
    if (step.next && hasOutcomes) {
      push('error', 'C2', `Step "${step.id}" cannot declare both "next" and "outcomes".`, [...path, 'next']);
    }
    if (hasOutcomes && !step.outcomeFrom?.trim()) {
      push('error', 'C2', `Step "${step.id}" declares "outcomes" without "outcomeFrom".`, [...path, 'outcomes']);
    }
    if (parentContainer && hasOutcomes) {
      push('error', 'C5', `Body step "${step.id}" inside "${parentContainer}" cannot branch with "outcomes".`, [
        ...path,
        'outcomes',
      ]);
    }
    if (parentContainer && meta?.capabilities.isContainer) {
      push('error', 'C5', `Nested container "${step.id}" inside "${parentContainer}" is not supported.`, [
        ...path,
        'stepType',
      ]);
    }

    if (!parentContainer && step.next && !topLevelIds.has(step.next)) {
      push('error', 'C3', `Step "${step.id}" next target "${step.next}" does not exist.`, [...path, 'next']);
    }

    if (step.outcomes) {
      for (const [key, target] of Object.entries(step.outcomes)) {
        if (!topLevelIds.has(target)) {
          push('error', 'C3', `Step "${step.id}" outcome "${key}" targets unknown step "${target}".`, [
            ...path,
            'outcomes',
            key,
          ]);
        }
      }
      if (meta?.outputEnumFields?.length) {
        const enumField = meta.outputEnumFields[0];
        const missing = enumField.values.filter((v) => !(v in step.outcomes!));
        if (missing.length > 0 && !step.default) {
          push(
            'error',
            'C4',
            `Step "${step.id}" does not cover enum outcomes [${missing.join(', ')}] and has no "default" route.`,
            [...path, 'outcomes'],
          );
        }
      }
    }

    if (step.default && !topLevelIds.has(step.default)) {
      push('error', 'C3', `Step "${step.id}" default target "${step.default}" does not exist.`, [...path, 'default']);
    }

    if (step.outputPath && !SIMPLE_JSONPATH_RE.test(step.outputPath)) {
      push(
        'error',
        'C9',
        `Step "${step.id}" outputPath "${step.outputPath}" must be a plain dotted JSONPath (no wildcards/filters/indexes).`,
        [...path, 'outputPath'],
      );
    }

    if (parentContainer && SIDE_EFFECT_ONLY_CONTAINERS.has(parentContainer.toLowerCase()) && step.outputPath) {
      push(
        'error',
        'C6',
        `Body step "${step.id}" inside "${parentContainer}" cannot declare outputPath (side-effect-only).`,
        [...path, 'outputPath'],
      );
    }

    if (step.onError) {
      if (step.onError.behavior === 'compensate' && (!step.onError.compensateWith || !topLevelIds.has(step.onError.compensateWith))) {
        push('error', 'C3', `Step "${step.id}" compensateWith target must name an existing step.`, [
          ...path,
          'onError',
          'compensateWith',
        ]);
      }
      if (step.onError.onExhausted === 'retry') {
        push('error', 'C11', `Step "${step.id}" onExhausted cannot be "retry".`, [...path, 'onError', 'onExhausted']);
      }
    } else if (!parentContainer && meta?.capabilities.supportsOnError) {
      push(
        'warning',
        'C13',
        `Step "${step.id}" omits onError (workflow-core defaults to uncapped 60s retry).`,
        [...path, 'id'],
      );
    }

    if (Array.isArray(step.do)) {
      step.do.forEach((child, idx) => checkStep(child, [...path, 'do', idx], step.stepType));
    }
    if (Array.isArray(step.branches)) {
      step.branches.forEach((branch, bIdx) =>
        branch.forEach((child, cIdx) => checkStep(child, [...path, 'branches', bIdx, cIdx], 'parallel')),
      );
    }
  };

  def.steps.forEach((step, idx) => checkStep(step, ['steps', idx]));
  return diagnostics;
}
