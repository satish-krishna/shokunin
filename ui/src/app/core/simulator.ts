import type { StatechartDefinitionModel } from './models';

function readPath(obj: Record<string, unknown>, path: string): unknown {
  return path.split('.').reduce<unknown>((acc, key) => {
    if (acc && typeof acc === 'object' && !Array.isArray(acc)) {
      return (acc as Record<string, unknown>)[key];
    }
    return undefined;
  }, obj);
}

function parseRhsLiteral(raw: string): unknown {
  const s = raw.trim();
  if ((s.startsWith("'") && s.endsWith("'")) || (s.startsWith('"') && s.endsWith('"'))) {
    return s.slice(1, -1);
  }
  if (s.startsWith('`') && s.endsWith('`')) {
    const inner = s.slice(1, -1).trim();
    if (inner === 'true') return true;
    if (inner === 'false') return false;
    if (inner === 'null') return null;
    const n = Number(inner);
    if (!Number.isNaN(n)) return n;
    return inner;
  }
  if (s === 'true') return true;
  if (s === 'false') return false;
  if (s === 'null') return null;
  const n = Number(s);
  return Number.isNaN(n) ? s : n;
}

/**
 * Evaluates common JMESPath boolean guard expressions (equality, ordering, &&, ||, bare boolean paths)
 * for local Statechart Studio dry-run simulation and demo command dispatch.
 */
export function evaluateJmesGuard(expr: string | undefined, data: Record<string, unknown>): boolean {
  if (!expr || !expr.trim()) {
    return true;
  }
  const orClauses = expr.split('||').map((c) => c.trim());
  return orClauses.some((clause) => {
    const andParts = clause.split('&&').map((p) => p.trim());
    return andParts.every((part) => {
      const m = part.match(/^([a-zA-Z_][a-zA-Z0-9_.]*)\s*(==|!=|>=|<=|>|<)\s*(.+)$/);
      if (!m) {
        return readPath(data, part) === true;
      }
      const [, path, op, rawRhs] = m;
      const lhs = readPath(data, path);
      const rhs = parseRhsLiteral(rawRhs);
      switch (op) {
        case '==':
          return lhs === rhs;
        case '!=':
          return lhs !== rhs;
        case '>=':
          return typeof lhs === 'number' && typeof rhs === 'number' && lhs >= rhs;
        case '<=':
          return typeof lhs === 'number' && typeof rhs === 'number' && lhs <= rhs;
        case '>':
          return typeof lhs === 'number' && typeof rhs === 'number' && lhs > rhs;
        case '<':
          return typeof lhs === 'number' && typeof rhs === 'number' && lhs < rhs;
        default:
          return false;
      }
    });
  });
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
): SimulationOutcome {
  const sDef = def.states[currentState];
  const transitions = sDef?.on?.[event] ?? [];
  for (const tr of transitions) {
    if (evaluateJmesGuard(tr.when, data)) {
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
