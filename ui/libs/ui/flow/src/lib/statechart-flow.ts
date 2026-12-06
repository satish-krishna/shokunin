import { Component, computed, input, output, viewChild } from '@angular/core';
import {
  EFConnectableSide,
  EFConnectionType,
  EFMarkerType,
  FCanvasComponent,
  type FCreateConnectionEvent,
  type FDeleteSelectedEvent,
  FFlowModule,
  type FMoveNodesEvent,
  type FReassignConnectionEvent,
  FZoomDirective,
  provideFFlow,
  withA11y,
} from '@foblex/flow';
import type { LayoutMap, StatechartDefinitionModel } from '../../../../../src/app/core/models';

export interface StatechartEdgeRef {
  from: string;
  to: string;
}

export interface StatechartEdgeReassignEvent {
  previousFrom: string;
  previousTo: string;
  nextFrom: string | null;
  nextTo: string | null;
}

interface ScNodeView {
  name: string;
  position: { x: number; y: number };
  isInitial: boolean;
  isTerminal: boolean;
  activity?: string;
  deadlineText?: string;
  transitionCount: number;
  isSelected: boolean;
  isActive: boolean;
  isVisited: boolean;
  canDelete: boolean;
  sourceConnectorId: string;
  targetConnectorId: string;
}

interface ScEdgeView {
  id: string;
  from: string;
  to: string;
  sourceId: string;
  targetId: string;
  label: string;
  isVisited: boolean;
  isHighlighted: boolean;
  isSelected: boolean;
}

@Component({
  selector: 'sk-statechart-flow',
  imports: [FFlowModule],
  providers: [provideFFlow(withA11y())],
  template: `
    <div class="sk-flow-frame">
      <f-flow
        fDraggable
        [fDraggableDisabled]="readonly()"
        [fInitialView]="true"
        (fFullRendered)="onFlowRendered()"
        (fMoveNodes)="onMoveNodes($event)"
        (fCreateConnection)="onCreateConnection($event)"
        (fReassignConnection)="onReassignConnection($event)"
        (fDeleteSelected)="onDeleteSelected($event)"
      >
        <f-background>
          <f-circle-pattern />
        </f-background>

        <f-canvas fZoom #canvas>
          @if (!readonly()) {
            <f-connection-for-create [fType]="connectionType" />
          }

          @for (edge of edges(); track edge.id) {
            <f-connection
              [fConnectionId]="edge.id"
              [fSourceId]="edge.sourceId"
              [fTargetId]="edge.targetId"
              [fType]="connectionType"
              [fReassignDisabled]="readonly()"
              [class.sk-edge-visited]="edge.isVisited"
              [class.sk-edge-highlight]="edge.isHighlighted"
              [class.sk-edge-selected]="edge.isSelected"
            >
              <svg viewBox="0 0 10 10" fMarker [type]="markerEnd" [height]="8" [width]="8" [refX]="7" [refY]="5">
                <path d="M 0 1 L 10 5 L 0 9 z" fill="currentColor" />
              </svg>
              <div
                fConnectionContent
                [position]="0.5"
                class="sk-edge-chip"
                [class.sk-edge-chip-visited]="edge.isVisited"
                [class.sk-edge-chip-selected]="edge.isSelected"
                (click)="onEdgeClick($event, edge.from, edge.to)"
              >
                <span>{{ edge.label }}</span>
                @if (!readonly()) {
                  <button
                    type="button"
                    fDragBlocker
                    class="sk-chip-remove"
                    [attr.aria-label]="'Remove transition from ' + edge.from + ' to ' + edge.to"
                    title="Remove transitions on this edge"
                    (click)="onEdgeDeleteClick($event, edge.from, edge.to)"
                  >
                    ×
                  </button>
                }
              </div>
            </f-connection>
          }

          @for (node of nodes(); track node.name) {
            <div
              fNode
              fDragHandle
              [fNodeId]="node.name"
              [fNodePosition]="node.position"
              [fNodeDraggingDisabled]="readonly()"
              class="sk-sc-node"
              [class.sk-sc-node-selected]="node.isSelected"
              [class.sk-sc-node-active]="node.isActive"
              [class.sk-sc-node-terminal]="node.isTerminal"
              [class.sk-sc-node-visited]="node.isVisited && !node.isActive"
              (click)="onNodeClick(node.name)"
            >
              <div
                fConnector
                fConnectorType="target"
                [fConnectorId]="node.targetConnectorId"
                [fConnectorMultiple]="true"
                [fConnectorConnectableSide]="sideLeft"
                class="sk-port sk-port-in"
                title="Drop transition here"
              ></div>

              <div class="sk-sc-node-head">
                @if (node.isInitial) {
                  <span class="sk-pill sk-pill-init">INIT</span>
                }
                <span class="sk-node-title">{{ node.name }}</span>
                @if (node.isTerminal) {
                  <span class="sk-pill sk-pill-term">END</span>
                }
                @if (!readonly() && node.canDelete) {
                  <button
                    type="button"
                    fDragBlocker
                    class="sk-node-remove"
                    [attr.aria-label]="'Delete state ' + node.name"
                    title="Delete state"
                    (click)="onNodeDeleteClick($event, node.name)"
                  >
                    ×
                  </button>
                }
              </div>

              <div class="sk-sc-node-sub">
                @if (node.activity) {
                  <span class="sk-act-tag">{{ node.activity }}</span>
                } @else if (node.isTerminal) {
                  <span class="sk-muted">terminal state</span>
                } @else {
                  <span class="sk-muted">
                    {{ node.transitionCount }} {{ node.transitionCount === 1 ? 'transition' : 'transitions' }}
                  </span>
                }
              </div>

              @if (node.deadlineText) {
                <div class="sk-deadline-tag">{{ node.deadlineText }}</div>
              }

              <div
                fConnector
                fConnectorType="source"
                [fConnectorId]="node.sourceConnectorId"
                [fConnectorMultiple]="true"
                [fConnectorSelfConnectable]="true"
                [fConnectorConnectableSide]="sideRight"
                class="sk-port sk-port-out"
                title="Drag to create transition"
              ></div>
            </div>
          }
        </f-canvas>

        @if (!readonly()) {
          <f-minimap [fMinSize]="132" />
        }
      </f-flow>

      <div class="sk-flow-hud">
        <button type="button" class="sk-hud-btn" aria-label="Zoom out" title="Zoom out" (click)="zoomOut()">−</button>
        <button type="button" class="sk-hud-btn" aria-label="Zoom in" title="Zoom in" (click)="zoomIn()">+</button>
        <button type="button" class="sk-hud-btn" (click)="fitView()">Fit</button>
        <button type="button" class="sk-hud-btn" (click)="resetView()">100%</button>
      </div>
    </div>
  `,
  styles: `
    :host {
      display: flex;
      flex: 1;
      height: 100%;
      min-height: 0;
      min-width: 0;
    }
    .sk-flow-frame {
      position: relative;
      flex: 1;
      height: 100%;
      min-height: 0;
      border-radius: var(--radius);
      border: 1px solid var(--border);
      background: var(--muted);
      overflow: hidden;
    }
    f-flow {
      display: block;
      width: 100%;
      height: 100%;
    }
    .sk-sc-node {
      position: relative;
      width: 12.75rem;
      min-height: 5.25rem;
      padding: 0.625rem 0.875rem;
      border-radius: var(--radius);
      background: var(--card);
      border: 1.5px solid var(--border);
      color: var(--card-foreground);
      cursor: grab;
      user-select: none;
    }
    .sk-sc-node:active {
      cursor: grabbing;
    }
    .sk-sc-node-selected {
      border-color: var(--primary);
      box-shadow: 0 0 0 2px color-mix(in srgb, var(--primary) 28%, transparent);
    }
    .sk-sc-node-active {
      border-color: var(--success);
      box-shadow: 0 0 0 3px color-mix(in srgb, var(--success) 32%, transparent);
    }
    .sk-sc-node-visited {
      border-color: color-mix(in srgb, var(--success) 60%, var(--border));
    }
    .sk-sc-node-terminal {
      outline: 2px dashed color-mix(in srgb, var(--border) 90%, transparent);
      outline-offset: -5px;
    }
    .sk-sc-node-head {
      display: flex;
      align-items: center;
      gap: 0.375rem;
    }
    .sk-node-title {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.8125rem;
      font-weight: 600;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
      flex: 1;
      min-width: 0;
    }
    .sk-node-remove {
      background: transparent;
      border: 0;
      color: var(--muted-foreground);
      font-size: 0.875rem;
      line-height: 1;
      padding: 0.0625rem 0.25rem;
      border-radius: 0.25rem;
      cursor: pointer;
      opacity: 0.7;
    }
    .sk-node-remove:hover {
      background: color-mix(in srgb, var(--destructive) 16%, transparent);
      color: var(--destructive);
      opacity: 1;
    }
    .sk-pill {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.6875rem;
      font-weight: 700;
      padding: 0.0625rem 0.3125rem;
      border-radius: 0.25rem;
    }
    .sk-pill-init {
      background: color-mix(in srgb, var(--primary) 18%, transparent);
      color: var(--primary);
    }
    .sk-pill-term {
      background: var(--secondary);
      color: var(--muted-foreground);
    }
    .sk-sc-node-sub {
      margin-top: 0.375rem;
      font-size: 0.75rem;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .sk-act-tag {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      color: var(--primary);
    }
    .sk-muted {
      color: var(--muted-foreground);
    }
    .sk-deadline-tag {
      margin-top: 0.375rem;
      padding: 0.125rem 0.375rem;
      border-radius: 0.25rem;
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      background: color-mix(in srgb, var(--warning) 16%, transparent);
      color: var(--warning);
      border: 1px solid color-mix(in srgb, var(--warning) 35%, transparent);
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .sk-port {
      position: absolute;
      top: 50%;
      width: 0.75rem;
      height: 0.75rem;
      margin-top: -0.375rem;
      border-radius: 9999px;
      cursor: crosshair;
      z-index: 2;
    }
    .sk-port-in {
      left: -0.375rem;
      background: var(--card);
      border: 2px solid var(--muted-foreground);
    }
    .sk-port-out {
      right: -0.375rem;
      background: var(--primary);
      border: 2px solid var(--card);
    }
    .sk-edge-chip {
      display: inline-flex;
      align-items: center;
      gap: 0.25rem;
      padding: 0.125rem 0.5rem;
      border-radius: 0.3125rem;
      background: var(--card);
      border: 1px solid var(--border);
      color: var(--card-foreground);
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      white-space: nowrap;
      cursor: pointer;
    }
    .sk-edge-chip-visited {
      border-color: var(--success);
      color: var(--success);
    }
    .sk-edge-chip-selected {
      border-color: var(--primary);
      box-shadow: 0 0 0 1px var(--primary);
    }
    .sk-chip-remove {
      background: transparent;
      border: 0;
      color: var(--muted-foreground);
      font-size: 0.875rem;
      line-height: 1;
      padding: 0 0.1875rem;
      border-radius: 0.25rem;
      cursor: pointer;
    }
    .sk-chip-remove:hover {
      background: color-mix(in srgb, var(--destructive) 16%, transparent);
      color: var(--destructive);
    }
    .sk-flow-hud {
      position: absolute;
      left: 0.75rem;
      bottom: 0.75rem;
      display: flex;
      align-items: center;
      gap: 0.375rem;
      padding: 0.25rem 0.5rem;
      border-radius: var(--radius);
      background: var(--card);
      border: 1px solid var(--border);
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      z-index: 5;
    }
    .sk-hud-btn {
      background: transparent;
      border: 0;
      color: var(--foreground);
      font-size: 0.75rem;
      cursor: pointer;
      padding: 0.125rem 0.375rem;
      border-radius: 0.25rem;
    }
    .sk-hud-btn:hover {
      background: var(--accent);
    }
  `,
})
export class SkStatechartFlow {
  readonly definition = input.required<StatechartDefinitionModel>();
  readonly layout = input<LayoutMap>({});
  readonly selectedState = input<string | null>(null);
  readonly selectedEdge = input<StatechartEdgeRef | null>(null);
  readonly activeState = input<string | null>(null);
  readonly visitedStates = input<ReadonlySet<string>>(new Set());
  readonly visitedEdges = input<ReadonlySet<string>>(new Set());
  readonly readonly = input<boolean>(false);

  readonly selectState = output<string>();
  readonly selectEdge = output<StatechartEdgeRef | null>();
  readonly nodesMoved = output<LayoutMap>();
  readonly transitionConnected = output<StatechartEdgeRef>();
  readonly transitionReassigned = output<StatechartEdgeReassignEvent>();
  readonly edgeDeleted = output<StatechartEdgeRef>();
  readonly stateDeleted = output<string>();

  protected readonly connectionType = EFConnectionType.BEZIER;
  protected readonly markerEnd = EFMarkerType.END_ALL_STATES;
  protected readonly sideLeft = EFConnectableSide.LEFT;
  protected readonly sideRight = EFConnectableSide.RIGHT;

  private readonly canvas = viewChild(FCanvasComponent);
  private readonly zoom = viewChild(FZoomDirective);

  protected readonly nodes = computed<ScNodeView[]>(() => {
    const def = this.definition();
    const lay = this.layout();
    const sel = this.selectedState();
    const act = this.activeState();
    const vis = this.visitedStates();
    const entries = Object.entries(def.states ?? {});
    const canDelete = entries.length > 1;
    return entries.map(([name, sDef], idx) => ({
      name,
      position: lay[name] ?? { x: 60 + (idx % 4) * 250, y: 60 + Math.floor(idx / 4) * 160 },
      isInitial: def.initial === name,
      isTerminal: !!sDef.terminal,
      activity: sDef.activity,
      deadlineText: sDef.deadline ? `${sDef.deadline.after} -> ${sDef.deadline.emit}` : undefined,
      transitionCount: Object.values(sDef.on ?? {}).reduce((sum, list) => sum + list.length, 0),
      isSelected: sel === name,
      isActive: act === name,
      isVisited: vis.has(name),
      canDelete,
      sourceConnectorId: `sc-out:${name}`,
      targetConnectorId: `sc-in:${name}`,
    }));
  });

  protected readonly edges = computed<ScEdgeView[]>(() => {
    const def = this.definition();
    const states = def.states ?? {};
    const sel = this.selectedState();
    const selEdge = this.selectedEdge();
    const visEdges = this.visitedEdges();
    const grouped = new Map<string, { from: string; to: string; events: string[]; guarded: boolean }>();

    for (const [from, sDef] of Object.entries(states)) {
      for (const [ev, list] of Object.entries(sDef.on ?? {})) {
        for (const tr of list) {
          if (!tr.to || !states[tr.to]) continue;
          const key = `${from}=>${tr.to}`;
          const entry = grouped.get(key) ?? { from, to: tr.to, events: [], guarded: false };
          entry.events.push(ev);
          if (tr.when) entry.guarded = true;
          grouped.set(key, entry);
        }
      }
    }

    return Array.from(grouped.entries()).map(([key, g]) => {
      const uniqueEvents = Array.from(new Set(g.events));
      const label =
        uniqueEvents.length === 1
          ? uniqueEvents[0] + (g.guarded ? ' [guard]' : '')
          : `${uniqueEvents[0]} +${uniqueEvents.length - 1}`;
      const isVisited = uniqueEvents.some((ev) => visEdges.has(`${g.from}|${ev}|${g.to}`));
      const isSelected = !!selEdge && selEdge.from === g.from && selEdge.to === g.to;
      return {
        id: `sc-edge:${key}`,
        from: g.from,
        to: g.to,
        sourceId: `sc-out:${g.from}`,
        targetId: `sc-in:${g.to}`,
        label,
        isVisited,
        isHighlighted: isSelected || sel === g.from || sel === g.to,
        isSelected,
      };
    });
  });

  protected onFlowRendered(): void {
    this.canvas()?.fitToScreen({ x: 48, y: 48 }, false, false, 1.05);
  }

  protected fitView(): void {
    this.canvas()?.fitToScreen({ x: 48, y: 48 }, true, false, 1.05);
  }

  protected resetView(): void {
    this.canvas()?.resetScaleAndCenter(true, false);
  }

  protected zoomIn(): void {
    this.zoom()?.zoomIn();
  }

  protected zoomOut(): void {
    this.zoom()?.zoomOut();
  }

  protected onMoveNodes(ev: FMoveNodesEvent): void {
    const next: LayoutMap = { ...this.layout() };
    for (const moved of ev.nodes) {
      next[moved.id] = { x: Math.round(moved.position.x), y: Math.round(moved.position.y) };
    }
    this.nodesMoved.emit(next);
  }

  protected onCreateConnection(ev: FCreateConnectionEvent): void {
    if (!ev.sourceId || !ev.targetId) return;
    const from = ev.sourceId.replace(/^sc-out:/, '');
    const to = ev.targetId.replace(/^sc-in:/, '');
    if (from && to) {
      this.transitionConnected.emit({ from, to });
    }
  }

  protected onReassignConnection(ev: FReassignConnectionEvent): void {
    if (this.readonly()) return;
    const previousFrom = ev.previousSourceId.replace(/^sc-out:/, '');
    const previousTo = ev.previousTargetId.replace(/^sc-in:/, '');
    const nextFrom = ev.nextSourceId ? ev.nextSourceId.replace(/^sc-out:/, '') : null;
    const nextTo = ev.nextTargetId ? ev.nextTargetId.replace(/^sc-in:/, '') : null;
    if (!previousFrom || !previousTo) return;
    if (!nextFrom || !nextTo) {
      this.edgeDeleted.emit({ from: previousFrom, to: previousTo });
      return;
    }
    if (previousFrom === nextFrom && previousTo === nextTo) return;
    this.transitionReassigned.emit({ previousFrom, previousTo, nextFrom, nextTo });
  }

  protected onDeleteSelected(ev: FDeleteSelectedEvent): void {
    if (this.readonly()) return;
    for (const connId of ev.connectionIds ?? []) {
      const parsed = this.parseEdgeId(connId);
      if (parsed) this.edgeDeleted.emit(parsed);
    }
    const stateCount = Object.keys(this.definition().states ?? {}).length;
    if (stateCount > 1) {
      for (const nodeId of ev.nodeIds ?? []) {
        this.stateDeleted.emit(nodeId);
      }
    }
  }

  protected onNodeClick(name: string): void {
    this.selectEdge.emit(null);
    this.selectState.emit(name);
  }

  protected onNodeDeleteClick(ev: MouseEvent, name: string): void {
    ev.stopPropagation();
    if (!this.readonly()) {
      this.stateDeleted.emit(name);
    }
  }

  protected onEdgeClick(ev: MouseEvent, fromState: string, toState: string): void {
    ev.stopPropagation();
    this.selectEdge.emit({ from: fromState, to: toState });
    this.selectState.emit(fromState);
  }

  protected onEdgeDeleteClick(ev: MouseEvent, fromState: string, toState: string): void {
    ev.stopPropagation();
    if (!this.readonly()) {
      this.edgeDeleted.emit({ from: fromState, to: toState });
    }
  }

  private parseEdgeId(connId: string): StatechartEdgeRef | null {
    if (!connId.startsWith('sc-edge:')) return null;
    const body = connId.slice('sc-edge:'.length);
    const sep = body.indexOf('=>');
    if (sep <= 0) return null;
    const from = body.slice(0, sep);
    const to = body.slice(sep + 2);
    return from && to ? { from, to } : null;
  }
}
