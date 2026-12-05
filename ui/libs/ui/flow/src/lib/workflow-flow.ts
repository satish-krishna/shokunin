import { Component, computed, input, output, viewChild } from '@angular/core';
import {
  EFConnectableSide,
  EFConnectionType,
  EFMarkerType,
  FCanvasComponent,
  type FCreateConnectionEvent,
  FFlowModule,
  type FMoveNodesEvent,
} from '@foblex/flow';
import type {
  DiscoveryStepModel,
  LayoutMap,
  StepDefinitionModel,
  WorkflowDefinitionModel,
} from '../../../../../src/app/core/models';

const CONTAINER_TYPES = new Set(['foreach', 'if', 'while', 'parallel', 'recur', 'schedule']);
const WRITEBACK_CONTAINERS = new Set(['if', 'while']);

interface WfOutcomePort {
  connectorId: string;
  key: string;
  label: string;
  isDefault: boolean;
}

interface WfGroupView {
  id: string;
  stepType: string;
  isEntry: boolean;
  isSelected: boolean;
  subtitle: string;
  allowsWriteBack: boolean;
  position: { x: number; y: number };
  size: { width: number; height: number };
  targetConnectorId: string;
  nextConnectorId: string;
}

interface WfChildNodeView {
  id: string;
  parentId: string;
  stepType: string;
  inputPath?: string;
  position: { x: number; y: number };
}

interface WfLeafNodeView {
  id: string;
  stepType: string;
  isEntry: boolean;
  isSelected: boolean;
  subtitle: string;
  missingOnError: boolean;
  position: { x: number; y: number };
  targetConnectorId: string;
  outcomePorts: WfOutcomePort[];
}

interface WfEdgeView {
  id: string;
  sourceId: string;
  targetId: string;
  label: string;
  isDefault: boolean;
}

@Component({
  selector: 'sk-workflow-flow',
  imports: [FFlowModule],
  template: `
    <div class="sk-flow-frame">
      <f-flow
        fDraggable
        [fDraggableDisabled]="readonly()"
        [fInitialView]="true"
        (fFullRendered)="onFlowRendered()"
        (fMoveNodes)="onMoveNodes($event)"
        (fCreateConnection)="onCreateConnection($event)"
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
              [class.sk-wf-edge-default]="edge.isDefault"
            >
              <svg viewBox="0 0 10 10" fMarker [type]="markerEnd" [height]="8" [width]="8" [refX]="7" [refY]="5">
                <path d="M 0 1 L 10 5 L 0 9 z" fill="currentColor" />
              </svg>
              <div fConnectionContent [position]="0.5" class="sk-edge-chip">
                {{ edge.label }}
              </div>
            </f-connection>
          }

          <!-- fGroup containers (foreach / if / while / parallel / recur / schedule) -->
          @for (grp of groups(); track grp.id) {
            <div
              fGroup
              fDragHandle
              [fGroupId]="grp.id"
              [fGroupPosition]="grp.position"
              [fGroupSize]="grp.size"
              [fGroupDraggingDisabled]="readonly()"
              class="sk-wf-group"
              [class.sk-wf-selected]="grp.isSelected"
              (click)="selectStep.emit(grp.id)"
            >
              <div
                fConnector
                fConnectorType="target"
                [fConnectorId]="grp.targetConnectorId"
                [fConnectorMultiple]="true"
                [fConnectorConnectableSide]="sideLeft"
                class="sk-port sk-port-in"
              ></div>

              <div class="sk-wf-group-head">
                <span class="sk-node-title">{{ grp.isEntry ? '> ' : '' }}{{ grp.id }}</span>
                <span class="sk-pill sk-pill-group">{{ grp.stepType }}</span>
              </div>
              <div class="sk-wf-group-sub">
                <span>{{ grp.subtitle }}</span>
                <span class="sk-muted">{{ grp.allowsWriteBack ? 'write-back ok' : 'side-effect only' }}</span>
              </div>

              <div
                fConnector
                fConnectorType="source"
                [fConnectorId]="grp.nextConnectorId"
                [fConnectorMultiple]="false"
                [fConnectorConnectableSide]="sideRight"
                class="sk-port sk-port-out"
                title="Drag to wire next step"
              ></div>
            </div>
          }

          <!-- Nested body steps parented via fNodeParentId -->
          @for (child of childNodes(); track child.id) {
            <div
              fNode
              [fNodeId]="child.id"
              [fNodeParentId]="child.parentId"
              [fNodePosition]="child.position"
              [fNodeDraggingDisabled]="true"
              class="sk-wf-child"
              (click)="onChildClick($event, child.parentId)"
            >
              <span class="sk-node-title">{{ child.id }}</span>
              <span class="sk-child-type">{{ child.stepType }}</span>
            </div>
          }

          <!-- Top-level leaf / branching / timer / event steps -->
          @for (node of leafNodes(); track node.id) {
            <div
              fNode
              fDragHandle
              [fNodeId]="node.id"
              [fNodePosition]="node.position"
              [fNodeDraggingDisabled]="readonly()"
              class="sk-wf-node"
              [class.sk-wf-selected]="node.isSelected"
              (click)="selectStep.emit(node.id)"
            >
              <div
                fConnector
                fConnectorType="target"
                [fConnectorId]="node.targetConnectorId"
                [fConnectorMultiple]="true"
                [fConnectorConnectableSide]="sideLeft"
                class="sk-port sk-port-in"
              ></div>

              <div class="sk-wf-node-head">
                <span class="sk-node-title">{{ node.isEntry ? '> ' : '' }}{{ node.id }}</span>
                <span class="sk-pill sk-pill-step">{{ node.stepType }}</span>
              </div>

              <div class="sk-wf-node-sub">{{ node.subtitle }}</div>

              @if (node.missingOnError) {
                <div class="sk-warn-tag">C13: uncapped retry</div>
              }

              <div class="sk-port-list">
                @for (port of node.outcomePorts; track port.connectorId) {
                  <div class="sk-port-row">
                    <span class="sk-port-label" [class.sk-muted]="port.isDefault">{{ port.label }}</span>
                    <div
                      fConnector
                      fConnectorType="source"
                      [fConnectorId]="port.connectorId"
                      [fConnectorMultiple]="false"
                      [fConnectorConnectableSide]="sideRight"
                      class="sk-port-inline"
                      [class.sk-port-inline-default]="port.isDefault"
                      [title]="'Drag to connect ' + port.label"
                    ></div>
                  </div>
                }
              </div>
            </div>
          }
        </f-canvas>

        @if (!readonly()) {
          <f-minimap [fMinSize]="132" />
        }
      </f-flow>

      <div class="sk-flow-hud">
        <span class="sk-hud-label">&#64;foblex/flow · fGroup</span>
        <button type="button" class="sk-hud-btn" (click)="fitView()">Fit</button>
        <button type="button" class="sk-hud-btn" (click)="resetView()">100%</button>
      </div>
    </div>
  `,
  styles: `
    :host {
      display: flex;
      flex: 1;
      min-height: 22rem;
      min-width: 0;
    }
    .sk-flow-frame {
      position: relative;
      flex: 1;
      min-height: 22rem;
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
    .sk-wf-node {
      position: relative;
      width: 13.75rem;
      padding: 0.625rem 0.75rem;
      border-radius: var(--radius);
      background: var(--card);
      border: 1.5px solid var(--border);
      color: var(--card-foreground);
      cursor: grab;
      user-select: none;
    }
    .sk-wf-group {
      position: relative;
      padding: 0.625rem 0.75rem;
      border-radius: var(--radius);
      background: color-mix(in srgb, var(--card) 82%, var(--muted));
      border: 1.5px dashed var(--info);
      color: var(--card-foreground);
      cursor: grab;
      user-select: none;
    }
    .sk-wf-selected {
      border-color: var(--primary);
      box-shadow: 0 0 0 2px color-mix(in srgb, var(--primary) 28%, transparent);
    }
    .sk-wf-child {
      width: 13.5rem;
      padding: 0.375rem 0.625rem;
      border-radius: 0.375rem;
      background: var(--card);
      border: 1px solid var(--border);
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 0.5rem;
      font-size: 0.75rem;
    }
    .sk-child-type {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      color: var(--muted-foreground);
    }
    .sk-wf-node-head,
    .sk-wf-group-head {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 0.375rem;
    }
    .sk-node-title {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      font-weight: 600;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .sk-pill {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.6875rem;
      padding: 0.0625rem 0.375rem;
      border-radius: 0.25rem;
      white-space: nowrap;
    }
    .sk-pill-step {
      background: var(--secondary);
      color: var(--primary);
    }
    .sk-pill-group {
      background: color-mix(in srgb, var(--info) 18%, transparent);
      color: var(--info);
    }
    .sk-wf-node-sub,
    .sk-wf-group-sub {
      margin-top: 0.3125rem;
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      color: var(--muted-foreground);
      display: flex;
      justify-content: space-between;
      gap: 0.375rem;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .sk-warn-tag {
      margin-top: 0.375rem;
      padding: 0.0625rem 0.375rem;
      border-radius: 0.25rem;
      font-size: 0.75rem;
      background: color-mix(in srgb, var(--warning) 16%, transparent);
      color: var(--warning);
    }
    .sk-port {
      position: absolute;
      top: 2rem;
      width: 0.75rem;
      height: 0.75rem;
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
    .sk-port-list {
      margin-top: 0.5rem;
      padding-top: 0.375rem;
      border-top: 1px solid var(--border);
      display: flex;
      flex-direction: column;
      gap: 0.25rem;
    }
    .sk-port-row {
      position: relative;
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: 0.375rem;
      min-height: 1.25rem;
    }
    .sk-port-label {
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      color: var(--primary);
      padding-right: 0.5rem;
    }
    .sk-port-inline {
      position: absolute;
      right: -1.125rem;
      width: 0.75rem;
      height: 0.75rem;
      border-radius: 9999px;
      background: var(--primary);
      border: 2px solid var(--card);
      cursor: crosshair;
    }
    .sk-port-inline-default {
      background: var(--muted-foreground);
    }
    .sk-muted {
      color: var(--muted-foreground);
    }
    .sk-edge-chip {
      padding: 0.125rem 0.5rem;
      border-radius: 0.3125rem;
      background: var(--card);
      border: 1px solid var(--border);
      color: var(--card-foreground);
      font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
      font-size: 0.75rem;
      white-space: nowrap;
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
    .sk-hud-label {
      color: var(--muted-foreground);
      padding-right: 0.25rem;
      border-right: 1px solid var(--border);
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
export class SkWorkflowFlow {
  readonly definition = input.required<WorkflowDefinitionModel>();
  readonly layout = input<LayoutMap>({});
  readonly discoverySteps = input<readonly DiscoveryStepModel[]>([]);
  readonly selectedStepId = input<string | null>(null);
  readonly readonly = input<boolean>(false);

  readonly selectStep = output<string>();
  readonly nodesMoved = output<LayoutMap>();
  readonly stepConnected = output<{ sourceId: string; outcomeKey: string | null; targetId: string }>();

  protected readonly connectionType = EFConnectionType.BEZIER;
  protected readonly markerEnd = EFMarkerType.END_ALL_STATES;
  protected readonly sideLeft = EFConnectableSide.LEFT;
  protected readonly sideRight = EFConnectableSide.RIGHT;

  private readonly canvas = viewChild(FCanvasComponent);

  private isContainerStep(step: StepDefinitionModel): boolean {
    return (
      CONTAINER_TYPES.has((step.stepType ?? '').toLowerCase()) ||
      (Array.isArray(step.do) && step.do.length > 0) ||
      (Array.isArray(step.branches) && step.branches.length > 0)
    );
  }

  private subtitleFor(step: StepDefinitionModel): string {
    if (step.delay) return `delay ${step.delay}`;
    if (step.foreach) return `${step.foreach}${step.runParallel ? ' (parallel)' : ''}`;
    if (step.if) return `if ${step.if}`;
    if (step.while) return `while ${step.while}`;
    if (step.schedule) return `schedule ${step.schedule}`;
    if (step.recur) return `every ${step.recur.every ?? '?'}`;
    if (step.waitFor) return `wait ${step.waitFor.event}`;
    if (step.publishEvent) return `pub ${step.publishEvent.event}`;
    if (step.inputPath) return `in: ${step.inputPath}`;
    return step.stepType;
  }

  protected readonly groups = computed<WfGroupView[]>(() => {
    const def = this.definition();
    const lay = this.layout();
    const sel = this.selectedStepId();
    return (def.steps ?? [])
      .map((step, idx) => ({ step, idx }))
      .filter(({ step }) => this.isContainerStep(step))
      .map(({ step, idx }) => {
        const bodyCount = step.do?.length ?? step.branches?.flat().length ?? 0;
        const pos = lay[step.id] ?? { x: 60 + (idx % 4) * 280, y: 60 + Math.floor(idx / 4) * 190 };
        return {
          id: step.id,
          stepType: step.stepType,
          isEntry: idx === 0,
          isSelected: sel === step.id,
          subtitle: this.subtitleFor(step),
          allowsWriteBack: WRITEBACK_CONTAINERS.has(step.stepType.toLowerCase()),
          position: pos,
          size: { width: 256, height: Math.max(132, 82 + bodyCount * 48) },
          targetConnectorId: `wf-in:${step.id}`,
          nextConnectorId: `wf-out:${step.id}:__next__`,
        };
      });
  });

  protected readonly childNodes = computed<WfChildNodeView[]>(() => {
    const def = this.definition();
    const lay = this.layout();
    const out: WfChildNodeView[] = [];
    (def.steps ?? []).forEach((step, idx) => {
      if (!this.isContainerStep(step)) return;
      const parentPos = lay[step.id] ?? { x: 60 + (idx % 4) * 280, y: 60 + Math.floor(idx / 4) * 190 };
      const children = step.do ?? step.branches?.flat() ?? [];
      children.forEach((child, cIdx) => {
        out.push({
          id: `${step.id}::${child.id}`,
          parentId: step.id,
          stepType: child.stepType,
          inputPath: child.inputPath,
          position: { x: parentPos.x + 18, y: parentPos.y + 68 + cIdx * 44 },
        });
      });
    });
    return out;
  });

  protected readonly leafNodes = computed<WfLeafNodeView[]>(() => {
    const def = this.definition();
    const lay = this.layout();
    const sel = this.selectedStepId();
    const stepsByName = new Map(this.discoverySteps().map((s) => [s.logicalName.toLowerCase(), s]));

    return (def.steps ?? [])
      .map((step, idx) => ({ step, idx }))
      .filter(({ step }) => !this.isContainerStep(step))
      .map(({ step, idx }) => {
        const meta = stepsByName.get((step.stepType ?? '').toLowerCase());
        const isBranch = !!step.outcomes && Object.keys(step.outcomes).length > 0;
        const outcomePorts: WfOutcomePort[] = isBranch
          ? [
              ...Object.keys(step.outcomes!).map((k) => ({
                connectorId: `wf-out:${step.id}:${k}`,
                key: k,
                label: k,
                isDefault: false,
              })),
              {
                connectorId: `wf-out:${step.id}:__default__`,
                key: '__default__',
                label: 'default',
                isDefault: true,
              },
            ]
          : [
              {
                connectorId: `wf-out:${step.id}:__next__`,
                key: '__next__',
                label: 'next',
                isDefault: false,
              },
            ];

        return {
          id: step.id,
          stepType: step.stepType,
          isEntry: idx === 0,
          isSelected: sel === step.id,
          subtitle: this.subtitleFor(step),
          missingOnError: !!meta?.capabilities.supportsOnError && !step.onError,
          position: lay[step.id] ?? { x: 60 + (idx % 4) * 260, y: 60 + Math.floor(idx / 4) * 180 },
          targetConnectorId: `wf-in:${step.id}`,
          outcomePorts,
        };
      });
  });

  protected readonly edges = computed<WfEdgeView[]>(() => {
    const def = this.definition();
    const ids = new Set((def.steps ?? []).map((s) => s.id));
    const list: WfEdgeView[] = [];

    for (const step of def.steps ?? []) {
      if (step.next && ids.has(step.next)) {
        list.push({
          id: `wf-edge:${step.id}:next:${step.next}`,
          sourceId: `wf-out:${step.id}:__next__`,
          targetId: `wf-in:${step.next}`,
          label: 'next',
          isDefault: false,
        });
      }
      if (step.outcomes) {
        for (const [k, target] of Object.entries(step.outcomes)) {
          if (target && ids.has(target)) {
            list.push({
              id: `wf-edge:${step.id}:${k}:${target}`,
              sourceId: `wf-out:${step.id}:${k}`,
              targetId: `wf-in:${target}`,
              label: k,
              isDefault: false,
            });
          }
        }
      }
      if (step.default && ids.has(step.default)) {
        list.push({
          id: `wf-edge:${step.id}:default:${step.default}`,
          sourceId: `wf-out:${step.id}:__default__`,
          targetId: `wf-in:${step.default}`,
          label: 'default',
          isDefault: true,
        });
      }
    }
    return list;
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

  protected onMoveNodes(ev: FMoveNodesEvent): void {
    const next: LayoutMap = { ...this.layout() };
    for (const moved of ev.nodes) {
      if (!moved.id.includes('::')) {
        next[moved.id] = { x: Math.round(moved.position.x), y: Math.round(moved.position.y) };
      }
    }
    this.nodesMoved.emit(next);
  }

  protected onCreateConnection(ev: FCreateConnectionEvent): void {
    if (!ev.sourceId || !ev.targetId) return;
    const targetId = ev.targetId.replace(/^wf-in:/, '');
    const rest = ev.sourceId.replace(/^wf-out:/, '');
    const sepIdx = rest.lastIndexOf(':');
    if (sepIdx <= 0) return;
    const sourceId = rest.slice(0, sepIdx);
    const key = rest.slice(sepIdx + 1);
    if (sourceId && targetId && sourceId !== targetId) {
      this.stepConnected.emit({
        sourceId,
        outcomeKey: key === '__next__' ? null : key,
        targetId,
      });
    }
  }

  protected onChildClick(ev: MouseEvent, parentId: string): void {
    ev.stopPropagation();
    this.selectStep.emit(parentId);
  }
}
