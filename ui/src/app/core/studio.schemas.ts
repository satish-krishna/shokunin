import { z } from 'zod';
import type { FormFieldMeta } from '../forms/form-field-meta';

const resourceIdRule = z
  .string()
  .min(1, 'ID is required (Rule C12).')
  .max(200, 'ID must be at most 200 characters (Rule C12).')
  .refine((v) => !v.includes('/'), 'ID may not contain "/" (Rule C12).');

const jsonObjectString = z
  .string()
  .min(2, 'Provide a JSON object (e.g. {}).')
  .refine((raw) => {
    try {
      const parsed: unknown = JSON.parse(raw);
      return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed);
    } catch {
      return false;
    }
  }, 'Must be a valid JSON object.');

export const createStatechartSchema = z.object({
  id: resourceIdRule.meta({
    label: 'Definition ID',
    control: 'text',
    placeholder: 'e.g. incident-response',
  } satisfies FormFieldMeta),
  entityType: z
    .string()
    .min(1, 'Entity type is required.')
    .meta({
      label: 'Entity type',
      control: 'text',
      placeholder: 'e.g. incident',
    } satisfies FormFieldMeta),
  displayName: z
    .string()
    .min(1, 'Display name is required.')
    .meta({
      label: 'Display name',
      control: 'text',
      placeholder: 'Incident Response Lifecycle',
    } satisfies FormFieldMeta),
});
export type CreateStatechartModel = z.infer<typeof createStatechartSchema>;

export const createWorkflowSchema = z.object({
  id: resourceIdRule.meta({
    label: 'Workflow ID',
    control: 'text',
    placeholder: 'e.g. deploy-canary',
  } satisfies FormFieldMeta),
  displayName: z
    .string()
    .min(1, 'Display name is required.')
    .meta({
      label: 'Display name',
      control: 'text',
      placeholder: 'Deploy Canary',
    } satisfies FormFieldMeta),
  description: z
    .string()
    .min(1, 'Description is required.')
    .meta({
      label: 'Description',
      control: 'textarea',
      placeholder: 'Describe what this workflow orchestrates.',
    } satisfies FormFieldMeta),
  category: z
    .string()
    .min(1, 'Category is required.')
    .meta({
      label: 'Category',
      control: 'text',
      placeholder: 'Engineering',
    } satisfies FormFieldMeta),
  inputLanguage: z
    .enum(['jsonpath', 'jmespath'])
    .meta({
      label: 'Input expression language',
      control: 'select',
      options: [
        { value: 'jsonpath', label: 'jsonpath (RFC 9535)' },
        { value: 'jmespath', label: 'jmespath' },
      ],
    } satisfies FormFieldMeta),
});
export type CreateWorkflowModel = z.infer<typeof createWorkflowSchema>;

export const createEntitySchema = z.object({
  id: resourceIdRule.meta({
    label: 'Entity ID',
    control: 'text',
    placeholder: 'e.g. entity-1042',
  } satisfies FormFieldMeta),
  definitionId: z
    .string()
    .min(1, 'Statechart definition is required.')
    .meta({
      label: 'Statechart definition',
      control: 'select',
      placeholder: 'Select statechart',
    } satisfies FormFieldMeta),
  parentId: z
    .string()
    .max(200, 'Parent ID must be at most 200 characters (Rule C12).')
    .refine((v) => !v.includes('/'), 'Parent ID may not contain "/" (Rule C12).')
    .meta({
      label: 'Parent entity (optional)',
      control: 'select',
      placeholder: 'None (root entity)',
    } satisfies FormFieldMeta),
  dataJson: jsonObjectString.meta({
    label: 'Initial data (JSON object)',
    control: 'textarea',
    placeholder: '{ "title": "New item" }',
  } satisfies FormFieldMeta),
});
export type CreateEntityModel = z.infer<typeof createEntitySchema>;

export const submitCommandSchema = z.object({
  commandId: resourceIdRule.meta({
    label: 'Command ID (idempotency key)',
    control: 'text',
    placeholder: 'cmd-1a2b3c',
  } satisfies FormFieldMeta),
  event: z
    .string()
    .min(1, 'Event name is required.')
    .refine((v) => !v.startsWith('activity.'), 'Events starting with "activity." are reserved (Rule C30).')
    .refine((v) => !v.startsWith('child.'), 'Events starting with "child." are reserved for hierarchy propagation.')
    .meta({
      label: 'Event type',
      control: 'text',
      placeholder: 'e.g. build.start',
    } satisfies FormFieldMeta),
  payloadJson: jsonObjectString.meta({
    label: 'Event payload (JSON object)',
    control: 'textarea',
    placeholder: '{}',
  } satisfies FormFieldMeta),
});
export type SubmitCommandModel = z.infer<typeof submitCommandSchema>;

export const connectionSchema = z.object({
  baseUrl: z
    .string()
    .min(1, 'Host URL is required.')
    .meta({
      label: 'Shokunin API URL',
      control: 'text',
      placeholder: 'http://127.0.0.1:5055',
    } satisfies FormFieldMeta),
  token: z
    .string()
    .meta({
      label: 'Bearer / LocalToken',
      control: 'text',
      placeholder: 'Keycloak JWT or desktop LocalToken',
    } satisfies FormFieldMeta),
});
export type ConnectionModel = z.infer<typeof connectionSchema>;
