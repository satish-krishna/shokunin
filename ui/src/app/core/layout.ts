import dagre from '@dagrejs/dagre';
import type { LayoutMap, StatechartDefinitionModel, WorkflowDefinitionModel } from './models';

/**
 * Computes a clean Left-to-Right Dagre layout for a Shokunin statechart.
 * Preserves existing node positions unless `force` is true.
 */
export function layoutStatechartGraph(
  def: StatechartDefinitionModel,
  existing: LayoutMap = {},
  force = false,
): LayoutMap {
  const g = new dagre.graphlib.Graph();
  g.setGraph({ rankdir: 'LR', nodesep: 72, ranksep: 115, marginx: 48, marginy: 48 });
  g.setDefaultEdgeLabel(() => ({}));

  const stateNames = Object.keys(def.states ?? {});
  for (const name of stateNames) {
    g.setNode(name, { width: 204, height: 92 });
  }

  for (const [from, sDef] of Object.entries(def.states ?? {})) {
    for (const transitions of Object.values(sDef.on ?? {})) {
      for (const tr of transitions) {
        if (tr.to && tr.to !== from && def.states[tr.to]) {
          g.setEdge(from, tr.to);
        }
      }
    }
  }

  dagre.layout(g);

  const next: LayoutMap = {};
  for (const name of stateNames) {
    if (!force && existing[name]) {
      next[name] = { ...existing[name] };
      continue;
    }
    const n = g.node(name);
    next[name] = n
      ? { x: Math.round(n.x - n.width / 2), y: Math.round(n.y - n.height / 2) }
      : { x: 60, y: 60 };
  }
  return next;
}

/**
 * Computes a clean Left-to-Right Dagre layout for a Shokunin workflow, sizing
 * container steps (foreach/if/while/parallel/recur/schedule) proportionally to their body steps.
 */
export function layoutWorkflowGraph(
  def: WorkflowDefinitionModel,
  existing: LayoutMap = {},
  force = false,
): LayoutMap {
  const g = new dagre.graphlib.Graph();
  g.setGraph({ rankdir: 'LR', nodesep: 68, ranksep: 120, marginx: 48, marginy: 48 });
  g.setDefaultEdgeLabel(() => ({}));

  const steps = def.steps ?? [];
  const stepIds = new Set(steps.map((s) => s.id));

  for (const step of steps) {
    const bodyCount = step.do?.length ?? step.branches?.flat().length ?? 0;
    const outcomeCount = step.outcomes ? Object.keys(step.outcomes).length + (step.default ? 1 : 0) : 0;
    const isContainer = bodyCount > 0 || ['foreach', 'if', 'while', 'parallel', 'recur', 'schedule'].includes(step.stepType.toLowerCase());
    const width = isContainer ? 256 : 220;
    const height = isContainer
      ? Math.max(150, 92 + bodyCount * 54)
      : outcomeCount > 0
        ? Math.max(118, 72 + outcomeCount * 26)
        : 96;
    g.setNode(step.id, { width, height });
  }

  for (const step of steps) {
    if (step.next && stepIds.has(step.next)) {
      g.setEdge(step.id, step.next);
    }
    if (step.outcomes) {
      for (const target of Object.values(step.outcomes)) {
        if (target && stepIds.has(target)) {
          g.setEdge(step.id, target);
        }
      }
    }
    if (step.default && stepIds.has(step.default)) {
      g.setEdge(step.id, step.default);
    }
  }

  dagre.layout(g);

  const next: LayoutMap = {};
  for (const step of steps) {
    if (!force && existing[step.id]) {
      next[step.id] = { ...existing[step.id] };
      continue;
    }
    const n = g.node(step.id);
    next[step.id] = n
      ? { x: Math.round(n.x - n.width / 2), y: Math.round(n.y - n.height / 2) }
      : { x: 60, y: 60 };
  }
  return next;
}
