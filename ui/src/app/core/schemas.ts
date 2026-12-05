import type {
  DiscoveryCapabilitiesModel,
  DiscoveryStepModel,
  DiscoveryWorkflowModel,
} from './models';

export const STATECHART_SCHEMA_URI = 'inmemory://shokunin/schemas/statechart.schema.json';
export const WORKFLOW_SCHEMA_URI = 'inmemory://shokunin/schemas/workflow.schema.json';

/**
 * Generates a dynamic Draft-07 JSON Schema for Shokunin statecharts populated with
 * live discovered workflow IDs for autocomplete inside Monaco Raw Mode.
 */
export function buildStatechartJsonSchema(
  workflows: readonly DiscoveryWorkflowModel[],
  capabilities: DiscoveryCapabilitiesModel,
): Record<string, unknown> {
  const workflowIds = workflows.map((w) => w.id);
  const activitySchema: Record<string, unknown> = {
    type: 'string',
    description: 'Workflow definition id launched automatically upon entering this state.',
  };
  if (workflowIds.length > 0) {
    activitySchema['enum'] = workflowIds;
  }

  return {
    $schema: 'http://json-schema.org/draft-07/schema#',
    title: 'Shokunin Statechart Definition',
    type: 'object',
    required: ['entityType', 'version', 'initial', 'states'],
    additionalProperties: false,
    properties: {
      entityType: {
        type: 'string',
        minLength: 1,
        description: 'Domain entity type managed by this statechart (e.g. "feature", "order").',
      },
      version: {
        type: 'integer',
        minimum: 1,
        description: 'Author-facing definition schema version (distinct from catalog version).',
      },
      metadata: {
        type: 'object',
        properties: {
          displayName: { type: 'string' },
          description: { type: 'string' },
          category: { type: 'string' },
          tags: { type: 'array', items: { type: 'string' } },
        },
      },
      dataSchema: {
        type: 'object',
        description: 'Open JSON Schema type-checking entity data at creation and on every transition.',
      },
      initial: {
        type: 'string',
        minLength: 1,
        description: 'Initial state name. Must exist in states and cannot declare an activity (C22).',
      },
      states: {
        type: 'object',
        minProperties: 1,
        additionalProperties: {
          type: 'object',
          additionalProperties: false,
          properties: {
            activity: activitySchema,
            terminal: {
              type: 'boolean',
              description: 'When true, entering this state marks the entity Completed and stamps closedAt.',
            },
            deadline: {
              type: 'object',
              required: ['after', 'emit'],
              additionalProperties: false,
              properties: {
                after: {
                  type: 'string',
                  description: 'ISO-8601 duration (e.g. "PT30M", "PT24H") or TimeSpan ("00:05:00").',
                },
                emit: {
                  type: 'string',
                  description: 'Event name emitted when the deadline expires (must be handled in "on").',
                },
              },
            },
            on: {
              type: 'object',
              description: `Map of event name to ordered transitions evaluated first-match-wins with ${capabilities.statechart.guardLanguage} guards.`,
              additionalProperties: {
                type: 'array',
                minItems: 1,
                items: {
                  type: 'object',
                  required: ['to'],
                  additionalProperties: false,
                  properties: {
                    when: {
                      type: 'string',
                      description: `Pure ${capabilities.statechart.guardLanguage} boolean guard evaluated over merged entity data.`,
                    },
                    to: {
                      type: 'string',
                      minLength: 1,
                      description: 'Target state name declared in states.',
                    },
                  },
                },
              },
            },
          },
        },
      },
    },
  };
}

/**
 * Generates a dynamic Draft-07 JSON Schema for Shokunin workflows populated with
 * live registered stepTypes and supported expression languages from Discovery.
 */
export function buildWorkflowJsonSchema(
  steps: readonly DiscoveryStepModel[],
  capabilities: DiscoveryCapabilitiesModel,
): Record<string, unknown> {
  const stepNames = steps.map((s) => s.logicalName);
  const stepTypeSchema: Record<string, unknown> = {
    type: 'string',
    description: 'Logical name of a host-registered SchemaStep or one of the 9 built-in shapes.',
  };
  if (stepNames.length > 0) {
    stepTypeSchema['enum'] = stepNames;
  }

  const stepItemSchema: Record<string, unknown> = {
    type: 'object',
    required: ['id', 'stepType'],
    properties: {
      id: { type: 'string', minLength: 1, description: 'Unique step id across the entire workflow.' },
      stepType: stepTypeSchema,
      inputPath: { type: 'string', description: 'Read expression in the workflow inputLanguage.' },
      outputPath: {
        type: 'string',
        pattern: '^\\$(\\.[a-zA-Z_][a-zA-Z0-9_]*)*$',
        description: 'Plain dotted JSONPath write location (no wildcards/filters).',
      },
      next: { type: 'string', description: 'Unconditional next step id (mutually exclusive with outcomes).' },
      outcomeFrom: { type: 'string', description: 'Expression selecting the routing key after step execution.' },
      outcomes: {
        type: 'object',
        additionalProperties: { type: 'string' },
        description: 'Map of outcome string value to target step id.',
      },
      default: { type: 'string', description: 'Fallback target step id when outcomeFrom matches no key.' },
      onError: {
        type: 'object',
        required: ['behavior'],
        properties: {
          behavior: { type: 'string', enum: ['retry', 'suspend', 'compensate', 'terminate'] },
          retryInterval: { type: 'string', description: 'TimeSpan string, e.g. "00:00:30".' },
          maxRetries: { type: 'integer', minimum: 0 },
          compensateWith: { type: 'string' },
          onExhausted: { type: 'string', enum: ['suspend', 'terminate', 'compensate'] },
        },
      },
      foreach: { type: 'string' },
      runParallel: { type: 'boolean' },
      if: { type: 'string' },
      while: { type: 'string' },
      delay: { type: 'string' },
      schedule: { type: 'string' },
      recur: {
        type: 'object',
        required: ['every', 'until'],
        properties: {
          every: { type: 'string' },
          until: { type: 'string' },
        },
      },
      waitFor: {
        type: 'object',
        required: ['event', 'key'],
        properties: {
          event: { type: 'string' },
          key: { type: 'string' },
        },
      },
      publishEvent: {
        type: 'object',
        required: ['event', 'key'],
        properties: {
          event: { type: 'string' },
          key: { type: 'string' },
          payload: { type: 'string' },
        },
      },
      do: { type: 'array', items: { type: 'object' } },
      branches: { type: 'array', items: { type: 'array', items: { type: 'object' } } },
    },
  };

  return {
    $schema: 'http://json-schema.org/draft-07/schema#',
    title: 'Shokunin Workflow Definition',
    type: 'object',
    required: ['id', 'version', 'metadata', 'steps'],
    properties: {
      id: { type: 'string', minLength: 1 },
      version: { type: 'integer', minimum: 1 },
      inputLanguage: {
        type: 'string',
        enum: capabilities.expressionLanguages.supported,
        default: capabilities.expressionLanguages.default,
      },
      metadata: {
        type: 'object',
        required: ['displayName', 'description', 'category'],
        properties: {
          displayName: { type: 'string', minLength: 1 },
          description: { type: 'string', minLength: 1 },
          category: { type: 'string', minLength: 1 },
          tags: { type: 'array', items: { type: 'string' } },
          emittedEvents: {
            type: 'array',
            items: {
              type: 'object',
              required: ['event'],
              properties: {
                event: { type: 'string', minLength: 1 },
                description: { type: 'string' },
                payloadSchema: { type: 'object' },
              },
            },
          },
          inputSchema: { type: 'object' },
          outputSchema: { type: 'object' },
        },
      },
      steps: {
        type: 'array',
        minItems: 1,
        items: stepItemSchema,
      },
    },
  };
}
