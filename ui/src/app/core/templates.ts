import type { StatechartDefinitionModel, WorkflowDefinitionModel } from './models';

export interface StatechartTemplate {
  readonly id: string;
  readonly name: string;
  readonly description: string;
  readonly category?: string;
  readonly create: () => { id: string; definition: StatechartDefinitionModel };
}

export interface WorkflowTemplate {
  readonly id: string;
  readonly name: string;
  readonly description: string;
  readonly category?: string;
  readonly create: () => { id: string; definition: WorkflowDefinitionModel };
}

export interface StudioTemplateCatalog {
  readonly statecharts: readonly StatechartTemplate[];
  readonly workflows: readonly WorkflowTemplate[];
}

export const BLANK_STATECHART_TEMPLATE: StatechartTemplate = {
  id: 'blank',
  name: 'Start Blank',
  description: 'A clean two-stage lifecycle (open → completed) you can customize step by step.',
  category: 'General',
  create: () => ({
    id: 'new-lifecycle',
    definition: {
      entityType: 'item',
      version: 1,
      metadata: {
        displayName: 'New Lifecycle',
        description: 'Tracks items from start to completion.',
        category: 'General',
      },
      dataSchema: {
        type: 'object',
        properties: {
          title: { type: 'string', description: 'Title' },
        },
        required: ['title'],
      },
      initial: 'open',
      states: {
        open: {
          on: {
            'item.completed': [{ to: 'completed' }],
          },
        },
        completed: {
          terminal: true,
          on: {},
        },
      },
    },
  }),
};

export const BLANK_WORKFLOW_TEMPLATE: WorkflowTemplate = {
  id: 'blank',
  name: 'Start Blank',
  description: 'A single-step automation skeleton ready for Discovery steps and routing.',
  category: 'General',
  create: () => ({
    id: 'new-workflow',
    definition: {
      id: 'new-workflow',
      version: 1,
      inputLanguage: 'jsonpath',
      metadata: {
        displayName: 'New Workflow',
        description: 'Automated workflow definition.',
        category: 'General',
        emittedEvents: [],
      },
      steps: [
        {
          id: 'step-1',
          stepType: 'http-call',
          inputPath: '$.request',
          outputPath: '$.response',
          onError: {
            behavior: 'retry',
            retryInterval: '00:00:30',
            maxRetries: 3,
            onExhausted: 'suspend',
          },
        },
      ],
    },
  }),
};

/**
 * Bare-bones default templates shipped by `@satish-krishna/shokunin-studio`.
 * Contains zero domain-specific models; host apps (such as Dojo) can inject custom
 * starter blueprints via `provideShokuninStudio({ templates })`.
 */
export const DEFAULT_STUDIO_TEMPLATES: StudioTemplateCatalog = {
  statecharts: [BLANK_STATECHART_TEMPLATE],
  workflows: [BLANK_WORKFLOW_TEMPLATE],
};

export function resolveStatechartTemplates(
  catalog: StudioTemplateCatalog | null | undefined,
): readonly StatechartTemplate[] {
  const provided = catalog?.statecharts ?? [];
  if (provided.length === 0) return [BLANK_STATECHART_TEMPLATE];
  const hasBlank = provided.some((t) => t.id === 'blank');
  return hasBlank ? provided : [BLANK_STATECHART_TEMPLATE, ...provided];
}

export function resolveWorkflowTemplates(
  catalog: StudioTemplateCatalog | null | undefined,
): readonly WorkflowTemplate[] {
  const provided = catalog?.workflows ?? [];
  if (provided.length === 0) return [BLANK_WORKFLOW_TEMPLATE];
  const hasBlank = provided.some((t) => t.id === 'blank');
  return hasBlank ? provided : [BLANK_WORKFLOW_TEMPLATE, ...provided];
}
