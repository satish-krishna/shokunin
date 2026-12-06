import type { DataSchemaModel } from './models';
import { formatLabelFromKey } from './guided-statechart';

export type SchemaFieldKind = 'string' | 'number' | 'integer' | 'boolean' | 'enum' | 'json';

export interface SchemaFormField {
  readonly name: string;
  readonly label: string;
  readonly kind: SchemaFieldKind;
  readonly required: boolean;
  readonly description: string;
  readonly enumValues: readonly string[];
}

export function extractSchemaFormFields(schema: DataSchemaModel | null | undefined): SchemaFormField[] {
  const props = schema?.properties;
  if (!props || typeof props !== 'object') return [];
  const requiredSet = new Set(schema?.required ?? []);

  return Object.entries(props).map(([name, spec]) => {
    const enumValues = Array.isArray(spec?.enum)
      ? spec.enum.filter((v): v is string => typeof v === 'string' && v.trim().length > 0)
      : [];
    let kind: SchemaFieldKind = 'string';
    if (enumValues.length > 0) {
      kind = 'enum';
    } else if (spec?.type === 'number') {
      kind = 'number';
    } else if (spec?.type === 'integer') {
      kind = 'integer';
    } else if (spec?.type === 'boolean') {
      kind = 'boolean';
    } else if (spec?.type === 'object' || spec?.type === 'array') {
      kind = 'json';
    }
    const desc = (spec?.description ?? '').trim();
    return {
      name,
      label: formatLabelFromKey(name),
      kind,
      required: requiredSet.has(name),
      description: desc,
      enumValues,
    };
  });
}

export function buildDefaultDataFromSchema(
  schema: DataSchemaModel | null | undefined,
): Record<string, unknown> {
  const fields = extractSchemaFormFields(schema);
  if (fields.length === 0) {
    return { title: 'New item' };
  }
  const result: Record<string, unknown> = {};
  for (const field of fields) {
    if (field.kind === 'enum') {
      result[field.name] = field.enumValues[0] ?? '';
    } else if (field.kind === 'boolean') {
      result[field.name] = false;
    } else if (field.kind === 'number' || field.kind === 'integer') {
      result[field.name] = 0;
    } else if (field.kind === 'json') {
      result[field.name] = {};
    } else {
      result[field.name] = '';
    }
  }
  return result;
}

export function coerceSchemaFieldValue(field: SchemaFormField, raw: string | boolean): unknown {
  if (field.kind === 'boolean') {
    return Boolean(raw);
  }
  const str = String(raw ?? '');
  if (field.kind === 'number') {
    if (str.trim() === '') return undefined;
    const parsed = Number(str);
    return Number.isFinite(parsed) ? parsed : str;
  }
  if (field.kind === 'integer') {
    if (str.trim() === '') return undefined;
    const parsed = Number.parseInt(str, 10);
    return Number.isFinite(parsed) ? parsed : str;
  }
  if (field.kind === 'json') {
    try {
      return JSON.parse(str);
    } catch {
      return str;
    }
  }
  return str;
}

export function validateDataAgainstSchema(
  schema: DataSchemaModel | null | undefined,
  data: Record<string, unknown>,
): Record<string, string> {
  const errors: Record<string, string> = {};
  const fields = extractSchemaFormFields(schema);
  for (const field of fields) {
    const val = data[field.name];
    if (field.required) {
      if (val === undefined || val === null || (typeof val === 'string' && val.trim() === '')) {
        errors[field.name] = `${field.label} is required.`;
        continue;
      }
    }
    if (val !== undefined && val !== null && val !== '') {
      if (field.kind === 'number' && (typeof val !== 'number' || !Number.isFinite(val))) {
        errors[field.name] = `${field.label} must be a valid number.`;
      } else if (field.kind === 'integer' && (typeof val !== 'number' || !Number.isInteger(val))) {
        errors[field.name] = `${field.label} must be a whole number.`;
      } else if (field.kind === 'enum' && !field.enumValues.includes(String(val))) {
        errors[field.name] = `Choose one of: ${field.enumValues.join(', ')}.`;
      }
    }
  }
  return errors;
}
