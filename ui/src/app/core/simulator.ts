import type { ChildSummaryModel, StatechartDefinitionModel } from './models';

type TokenKind =
  | 'ident'
  | 'string'
  | 'backtick'
  | 'number'
  | 'op'
  | 'and'
  | 'or'
  | 'lparen'
  | 'rparen'
  | 'eof';

interface Token {
  kind: TokenKind;
  value: string;
}

function tokenize(expr: string): Token[] {
  const tokens: Token[] = [];
  let i = 0;
  while (i < expr.length) {
    const ch = expr[i];
    if (/\s/.test(ch)) {
      i++;
      continue;
    }
    if (ch === '(') {
      tokens.push({ kind: 'lparen', value: '(' });
      i++;
      continue;
    }
    if (ch === ')') {
      tokens.push({ kind: 'rparen', value: ')' });
      i++;
      continue;
    }
    if (expr.startsWith('&&', i)) {
      tokens.push({ kind: 'and', value: '&&' });
      i += 2;
      continue;
    }
    if (expr.startsWith('||', i)) {
      tokens.push({ kind: 'or', value: '||' });
      i += 2;
      continue;
    }
    if (expr.startsWith('==', i) || expr.startsWith('!=', i) || expr.startsWith('>=', i) || expr.startsWith('<=', i)) {
      tokens.push({ kind: 'op', value: expr.slice(i, i + 2) });
      i += 2;
      continue;
    }
    if (ch === '>' || ch === '<') {
      tokens.push({ kind: 'op', value: ch });
      i++;
      continue;
    }
    if (ch === "'" || ch === '"') {
      const quote = ch;
      let j = i + 1;
      while (j < expr.length && expr[j] !== quote) j++;
      tokens.push({ kind: 'string', value: expr.slice(i + 1, j) });
      i = j + 1;
      continue;
    }
    if (ch === '`') {
      let j = i + 1;
      while (j < expr.length && expr[j] !== '`') j++;
      tokens.push({ kind: 'backtick', value: expr.slice(i + 1, j) });
      i = j + 1;
      continue;
    }
    if (/[0-9]/.test(ch) || (ch === '-' && /[0-9]/.test(expr[i + 1] ?? ''))) {
      let j = i + 1;
      while (j < expr.length && /[0-9.]/.test(expr[j])) j++;
      tokens.push({ kind: 'number', value: expr.slice(i, j) });
      i = j;
      continue;
    }
    if (/[a-zA-Z_]/.test(ch)) {
      let j = i + 1;
      while (j < expr.length && /[a-zA-Z0-9_.]/.test(expr[j])) j++;
      tokens.push({ kind: 'ident', value: expr.slice(i, j) });
      i = j;
      continue;
    }
    i++;
  }
  tokens.push({ kind: 'eof', value: '' });
  return tokens;
}

function readPath(obj: Record<string, unknown>, path: string): unknown {
  return path.split('.').reduce<unknown>((acc, key) => {
    if (acc && typeof acc === 'object' && !Array.isArray(acc)) {
      return (acc as Record<string, unknown>)[key];
    }
    return undefined;
  }, obj);
}

function parseBacktick(raw: string): unknown {
  const inner = raw.trim();
  if (inner === 'true') return true;
  if (inner === 'false') return false;
  if (inner === 'null') return null;
  try {
    return JSON.parse(inner);
  } catch {
    const n = Number(inner);
    return Number.isNaN(n) ? inner : n;
  }
}

/** JMESPath truthiness: numbers (including 0) are truthy; null/undefined/false/""/[]/{} are falsy. */
function isJmesTruthy(val: unknown): boolean {
  if (val === null || val === undefined || val === false || val === '') return false;
  if (Array.isArray(val)) return val.length > 0;
  if (typeof val === 'object') return Object.keys(val).length > 0;
  return true;
}

function resolveIdentifier(
  ident: string,
  data: Record<string, unknown>,
  children?: ChildSummaryModel,
): unknown {
  if (ident === 'true') return true;
  if (ident === 'false') return false;
  if (ident === 'null') return null;
  const effectiveChildren =
    children ??
    (data['children'] && typeof data['children'] === 'object' && !Array.isArray(data['children'])
      ? (data['children'] as ChildSummaryModel)
      : undefined);
  if (ident === 'children') return effectiveChildren ?? null;
  if (ident.startsWith('children.')) {
    return effectiveChildren
      ? readPath(effectiveChildren as unknown as Record<string, unknown>, ident.slice('children.'.length))
      : null;
  }
  if (ident === 'data') return 'data' in data ? data['data'] : data;
  if (ident.startsWith('data.')) {
    const inner = 'data' in data && data['data'] && typeof data['data'] === 'object' ? (data['data'] as Record<string, unknown>) : data;
    return readPath(inner, ident.slice('data.'.length));
  }
  return readPath(data, ident);
}

/**
 * Evaluates JMESPath boolean guard expressions (equality, ordering, &&, ||, parenthesized
 * grouping, coalescing fallbacks like `(children.byType.bug.active || \`0\`) == \`0\``, and
 * `data.*` / `children.*` roots) for local Statechart Studio dry-run simulation and demo dispatch.
 */
export function evaluateJmesGuard(
  expr: string | undefined,
  data: Record<string, unknown>,
  children?: ChildSummaryModel,
): boolean {
  if (!expr || !expr.trim()) {
    return true;
  }

  const tokens = tokenize(expr);
  let pos = 0;
  const peek = (): Token => tokens[pos] ?? { kind: 'eof', value: '' };
  const consume = (): Token => tokens[pos++] ?? { kind: 'eof', value: '' };

  const parseOr = (): unknown => {
    let left = parseAnd();
    while (peek().kind === 'or') {
      consume();
      const right = parseAnd();
      left = isJmesTruthy(left) ? left : right;
    }
    return left;
  };

  const parseAnd = (): unknown => {
    let left = parseComparison();
    while (peek().kind === 'and') {
      consume();
      const right = parseComparison();
      left = isJmesTruthy(left) ? right : left;
    }
    return left;
  };

  const parseComparison = (): unknown => {
    const left = parsePrimary();
    if (peek().kind !== 'op') {
      return left;
    }
    const op = consume().value;
    const right = parsePrimary();
    switch (op) {
      case '==':
        return (left ?? null) === (right ?? null);
      case '!=':
        return (left ?? null) !== (right ?? null);
      case '>=':
        return typeof left === 'number' && typeof right === 'number' ? left >= right : null;
      case '<=':
        return typeof left === 'number' && typeof right === 'number' ? left <= right : null;
      case '>':
        return typeof left === 'number' && typeof right === 'number' ? left > right : null;
      case '<':
        return typeof left === 'number' && typeof right === 'number' ? left < right : null;
      default:
        return false;
    }
  };

  const parsePrimary = (): unknown => {
    const tok = peek();
    if (tok.kind === 'lparen') {
      consume();
      const val = parseOr();
      if (peek().kind === 'rparen') consume();
      return val;
    }
    if (tok.kind === 'string') {
      consume();
      return tok.value;
    }
    if (tok.kind === 'backtick') {
      consume();
      return parseBacktick(tok.value);
    }
    if (tok.kind === 'number') {
      consume();
      return Number(tok.value);
    }
    if (tok.kind === 'ident') {
      consume();
      return resolveIdentifier(tok.value, data, children);
    }
    return null;
  };

  return parseOr() === true;
}

export interface SimulationOutcome {
  status: 'applied' | 'dropped_unhandled';
  from: string;
  to: string;
  event: string;
  guard: string | null;
  detail: string;
}

export function simulateStatechartEvent(
  def: StatechartDefinitionModel,
  currentState: string,
  data: Record<string, unknown>,
  event: string,
  children?: ChildSummaryModel,
): SimulationOutcome {
  const sDef = def.states[currentState];
  const transitions = sDef?.on?.[event] ?? [];
  for (const tr of transitions) {
    if (evaluateJmesGuard(tr.when, data, children)) {
      return {
        status: 'applied',
        from: currentState,
        to: tr.to,
        event,
        guard: tr.when ?? null,
        detail: `Transitioned ${currentState} → ${tr.to}${tr.when ? ` (matched guard: ${tr.when})` : ' (unguarded)'}.`,
      };
    }
  }
  return {
    status: 'dropped_unhandled',
    from: currentState,
    to: currentState,
    event,
    guard: null,
    detail: `State "${currentState}" has no matching transition for "${event}".`,
  };
}
