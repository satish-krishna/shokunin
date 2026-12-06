import type { DataSchemaModel, StatechartDefinitionModel } from './models';

export type GuardOperator = '==' | '!=' | '>' | '>=' | '<' | '<=';

export const GUARD_OPERATORS: readonly { value: GuardOperator; label: string }[] = [
  { value: '==', label: 'equals' },
  { value: '!=', label: 'does not equal' },
  { value: '>', label: 'is greater than' },
  { value: '>=', label: 'is at least' },
  { value: '<', label: 'is less than' },
  { value: '<=', label: 'is at most' },
];

export type GuardCombinator = 'and' | 'or';

export interface GuidedGuardClause {
  field: string;
  operator: GuardOperator;
  value: string;
}

export interface HierarchyGuardPreset {
  readonly id: string;
  readonly label: string;
  readonly expression: string;
  readonly description: string;
}

export const HIERARCHY_GUARD_PRESETS: readonly HierarchyGuardPreset[] = [
  {
    id: 'all-children-complete',
    label: 'All child items completed',
    expression: 'children.active == `0`',
    description: 'Allows transition only when no direct child items are still active.',
  },
  {
    id: 'has-children-and-all-complete',
    label: 'Has at least one child and all completed',
    expression: 'children.total > `0` && children.active == `0`',
    description: 'Requires at least one direct child and zero active children.',
  },
  {
    id: 'no-failed-children',
    label: 'No child items failed',
    expression: 'children.failed == `0`',
    description: 'Blocks transition if any direct child item is in Failed status.',
  },
];

export type ParsedGuard =
  | { kind: 'none' }
  | { kind: 'preset'; presetId: string; raw: string }
  | { kind: 'structured'; combinator: GuardCombinator; clauses: GuidedGuardClause[] }
  | { kind: 'custom'; raw: string };

export type SlaUnit = 'M' | 'H' | 'D';

export interface ParsedSlaDuration {
  isStandard: boolean;
  amount: string;
  unit: SlaUnit;
  raw: string;
}

export function slugifyIdentifier(raw: string, fallback = 'item'): string {
  const cleaned = (raw ?? '')
    .toLowerCase()
    .trim()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '');
  return cleaned || fallback;
}

export function keyifyIdentifier(raw: string, fallback = 'field'): string {
  const cleaned = (raw ?? '')
    .toLowerCase()
    .trim()
    .replace(/[^a-z0-9]+/g, '_')
    .replace(/^_+|_+$/g, '');
  return cleaned || fallback;
}

export function formatLabelFromKey(key: string): string {
  const clean = (key ?? '').trim();
  if (!clean) return '';
  return clean
    .replace(/[._-]+/g, ' ')
    .replace(/([a-z])([A-Z])/g, '$1 $2')
    .replace(/\b\w/g, (c) => c.toUpperCase());
}

export function parseSlaDuration(iso: string | undefined): ParsedSlaDuration {
  const trimmed = (iso ?? '').trim();
  if (!trimmed) {
    return { isStandard: true, amount: '', unit: 'H', raw: '' };
  }
  const timeMatch = /^PT(\d+)([MH])$/i.exec(trimmed);
  if (timeMatch) {
    return {
      isStandard: true,
      amount: timeMatch[1],
      unit: timeMatch[2].toUpperCase() as SlaUnit,
      raw: trimmed,
    };
  }
  const dayMatch = /^P(\d+)D$/i.exec(trimmed);
  if (dayMatch) {
    return {
      isStandard: true,
      amount: dayMatch[1],
      unit: 'D',
      raw: trimmed,
    };
  }
  return { isStandard: false, amount: '', unit: 'H', raw: trimmed };
}

export function formatSlaDuration(amount: string, unit: SlaUnit): string {
  const num = Number.parseInt(amount.trim(), 10);
  if (!Number.isFinite(num) || num <= 0) return '';
  return unit === 'D' ? `P${num}D` : `PT${num}${unit}`;
}

export function describeSlaDuration(iso: string | undefined): string {
  const parsed = parseSlaDuration(iso);
  if (!parsed.raw) return '';
  if (!parsed.isStandard) return parsed.raw;
  const n = Number(parsed.amount);
  if (parsed.unit === 'M') return `${n} ${n === 1 ? 'minute' : 'minutes'}`;
  if (parsed.unit === 'H') return `${n} ${n === 1 ? 'hour' : 'hours'}`;
  return `${n} ${n === 1 ? 'day' : 'days'}`;
}

const SINGLE_CLAUSE_RE =
  /^(?:data\.)?([a-zA-Z_][a-zA-Z0-9_]*)\s*(==|!=|>=|<=|>|<)\s*(?:'([^']*)'|"([^"]*)"|`([^`]*)`|(-?\d+(?:\.\d+)?))$/;

function normalizeExpr(expr: string): string {
  return expr.replace(/\s+/g, ' ').trim();
}

function splitTopLevel(expr: string, sep: '&&' | '||'): string[] | null {
  const parts: string[] = [];
  let depth = 0;
  let inQuote: string | null = null;
  let start = 0;

  for (let i = 0; i < expr.length; i++) {
    const ch = expr[i];
    if (inQuote) {
      if (ch === inQuote) inQuote = null;
      continue;
    }
    if (ch === "'" || ch === '"' || ch === '`') {
      inQuote = ch;
      continue;
    }
    if (ch === '(') {
      depth++;
      continue;
    }
    if (ch === ')') {
      depth--;
      if (depth < 0) return null;
      continue;
    }
    if (depth === 0 && expr.startsWith(sep, i)) {
      parts.push(expr.slice(start, i).trim());
      i += sep.length - 1;
      start = i + 1;
    }
  }
  if (depth !== 0 || inQuote) return null;
  parts.push(expr.slice(start).trim());
  return parts;
}

function parseClause(raw: string): GuidedGuardClause | null {
  const m = SINGLE_CLAUSE_RE.exec(raw.trim());
  if (!m) return null;
  const field = m[1];
  const operator = m[2] as GuardOperator;
  const value = m[3] ?? m[4] ?? m[5] ?? m[6] ?? '';
  return { field, operator, value };
}

/**
 * Losslessly parses a JMESPath guard expression into a structured model for Guided mode.
 * Recognized hierarchy presets and flat ALL (&&) / ANY (||) comparisons over declared
 * dataSchema fields become editable controls; any complex or unrecognized expression is
 * returned as `{ kind: 'custom', raw }` and preserved verbatim.
 */
export function parseGuardExpression(
  expr: string | undefined,
  schema?: DataSchemaModel,
): ParsedGuard {
  const trimmed = (expr ?? '').trim();
  if (!trimmed) return { kind: 'none' };

  const normalized = normalizeExpr(trimmed);
  const preset = HIERARCHY_GUARD_PRESETS.find((p) => normalizeExpr(p.expression) === normalized);
  if (preset) {
    return { kind: 'preset', presetId: preset.id, raw: trimmed };
  }

  // Reject mixed && and || or parenthesized grouping — keep lossless as custom expression.
  const andParts = splitTopLevel(trimmed, '&&');
  const orParts = splitTopLevel(trimmed, '||');
  if (!andParts || !orParts) {
    return { kind: 'custom', raw: trimmed };
  }
  if (andParts.length > 1 && orParts.length > 1) {
    return { kind: 'custom', raw: trimmed };
  }

  const combinator: GuardCombinator = orParts.length > 1 ? 'or' : 'and';
  const rawClauses = combinator === 'or' ? orParts : andParts;
  const declaredProps = schema?.properties ? new Set(Object.keys(schema.properties)) : null;

  const clauses: GuidedGuardClause[] = [];
  for (const part of rawClauses) {
    const parsed = parseClause(part);
    if (!parsed) return { kind: 'custom', raw: trimmed };
    if (declaredProps && declaredProps.size > 0 && !declaredProps.has(parsed.field)) {
      return { kind: 'custom', raw: trimmed };
    }
    clauses.push(parsed);
  }

  if (clauses.length === 0) return { kind: 'custom', raw: trimmed };
  return { kind: 'structured', combinator, clauses };
}

function formatLiteralForField(
  fieldName: string,
  rawValue: string,
  schema?: DataSchemaModel,
): string {
  const fieldType = schema?.properties?.[fieldName]?.type ?? 'string';
  const trimmed = rawValue.trim();
  if (fieldType === 'number' || fieldType === 'integer') {
    const n = Number(trimmed);
    return `\`${Number.isFinite(n) ? n : 0}\``;
  }
  if (fieldType === 'boolean') {
    const b = trimmed.toLowerCase() === 'true';
    return `\`${b}\``;
  }
  const escaped = rawValue.replace(/'/g, "\\'");
  return `'${escaped}'`;
}

export function compileGuardModel(guard: ParsedGuard, schema?: DataSchemaModel): string | undefined {
  if (guard.kind === 'none') return undefined;
  if (guard.kind === 'custom') return guard.raw;
  if (guard.kind === 'preset') {
    const found = HIERARCHY_GUARD_PRESETS.find((p) => p.id === guard.presetId);
    return found ? found.expression : guard.raw;
  }
  const validClauses = guard.clauses.filter((c) => c.field.trim().length > 0);
  if (validClauses.length === 0) return undefined;
  const joiner = guard.combinator === 'or' ? ' || ' : ' && ';
  return validClauses
    .map((c) => `${c.field} ${c.operator} ${formatLiteralForField(c.field, c.value, schema)}`)
    .join(joiner);
}

export function summarizeStatechartPlainEnglish(def: StatechartDefinitionModel): string[] {
  const bullets: string[] = [];
  const states = def.states ?? {};
  const stateNames = Object.keys(states);

  if (def.initial) {
    bullets.push(`New "${def.metadata?.displayName || def.entityType}" items start in stage "${def.initial}".`);
  }

  const schemaCount = Object.keys(def.dataSchema?.properties ?? {}).length;
  const reqCount = def.dataSchema?.required?.length ?? 0;
  if (schemaCount > 0) {
    bullets.push(`Each item collects ${schemaCount} data field(s) (${reqCount} required).`);
  }

  for (const name of stateNames) {
    const st = states[name];
    if (st.activity) {
      bullets.push(`Entering "${name}" automatically runs workflow "${st.activity}".`);
    }
    if (st.deadline?.after && st.deadline?.emit) {
      const target = st.on?.[st.deadline.emit]?.[0]?.to;
      const readable = describeSlaDuration(st.deadline.after);
      bullets.push(
        target
          ? `If "${name}" waits longer than ${readable}, it escalates to "${target}" (${st.deadline.emit}).`
          : `Stage "${name}" has an SLA timer of ${readable} emitting "${st.deadline.emit}".`,
      );
    }
  }

  const terminals = stateNames.filter((n) => states[n]?.terminal);
  bullets.push(
    terminals.length > 0
      ? `Final / completed stages: ${terminals.join(', ')}.`
      : 'No final stages marked yet (items will remain open indefinitely).',
  );

  return bullets;
}
