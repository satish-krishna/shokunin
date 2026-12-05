import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  type ChildSummaryModel,
  type CreateEntityModel,
  type DefinitionSummaryModel,
  type EntityRecordModel,
  type EntityTransitionModel,
  type LayoutMap,
  type StatechartDefinitionModel,
  StudioService,
  type SubmitCommandModel,
  type WorkflowRunModel,
  layoutStatechartGraph,
} from '../core';
import { PreferencesService } from '../preferences/preferences.service';
import type { DefinitionOption } from '../ui/create-entity-form/create-entity-form';

function mintKey(prefix: string): string {
  return `${prefix}-${Math.random().toString(16).slice(2, 8)}`;
}

@Injectable()
export class EntitiesViewModel {
  private readonly studio = inject(StudioService);
  private readonly prefs = inject(PreferencesService);
  private readonly router = inject(Router);

  readonly isDark = computed(() => this.prefs.isDark());
  readonly canWrite = computed(() => this.studio.hasScope('entities:write'));
  readonly canSubmitCommand = computed(() => this.studio.hasScope('commands:submit'));

  readonly entities = signal<EntityRecordModel[]>([]);
  readonly statechartDefs = signal<DefinitionSummaryModel[]>([]);
  readonly statusFilter = signal('all');
  readonly searchFilter = signal('');

  readonly selectedEntity = signal<EntityRecordModel | null>(null);
  readonly selectedChildSummary = signal<ChildSummaryModel | null>(null);
  readonly transitions = signal<EntityTransitionModel[]>([]);
  readonly pinnedStatechart = signal<StatechartDefinitionModel | null>(null);
  readonly pinnedLayout = signal<LayoutMap>({});
  readonly activeRun = signal<WorkflowRunModel | null>(null);

  readonly commandSeed = signal<SubmitCommandModel>({
    commandId: mintKey('cmd'),
    event: '',
    payloadJson: '{}',
  });
  readonly lastSubmittedCommand = signal<SubmitCommandModel | null>(null);

  readonly definitionOptions = computed<DefinitionOption[]>(() =>
    this.statechartDefs().map((d) => ({ id: d.id, label: `${d.id} (v${d.version})` })),
  );

  readonly parentOptions = computed<DefinitionOption[]>(() => [
    { id: '', label: 'None (root entity)' },
    ...this.entities().map((e) => ({ id: e.id, label: `${e.id} (${e.entityType} · ${e.state})` })),
  ]);

  readonly selectedChildren = computed<EntityRecordModel[]>(() => {
    const sel = this.selectedEntity();
    if (!sel) return [];
    return this.entities().filter((e) => e.parentId === sel.id);
  });

  readonly createSeed = computed<CreateEntityModel>(() => ({
    id: mintKey('ent'),
    definitionId: this.statechartDefs()[0]?.id ?? '',
    parentId: '',
    dataJson: '{\n  "title": "New item"\n}',
  }));

  readonly visitedStates = computed(() => new Set(this.transitions().map((t) => t.to)));
  readonly visitedEdges = computed(
    () => new Set(this.transitions().map((t) => `${t.from}|${t.event}|${t.to}`)),
  );

  readonly suggestedEvents = computed(() => {
    const ent = this.selectedEntity();
    const sc = this.pinnedStatechart();
    if (!ent || !sc) return [];
    const sDef = sc.states[ent.state];
    return Object.keys(sDef?.on ?? {}).filter((ev) => !ev.startsWith('activity.') && !ev.startsWith('child.'));
  });

  readonly selectedEntityDataJson = computed(() =>
    JSON.stringify(this.selectedEntity()?.data ?? {}, null, 2),
  );

  readonly reversedTransitions = computed(() => [...this.transitions()].reverse());

  constructor() {
    effect(() => {
      const _backend = this.studio.backend();
      void this.loadAll();
    });

    effect(() => {
      const focusId = this.studio.focusEntityId();
      if (focusId) {
        this.studio.focusEntityId.set(null);
        void this.selectEntity(focusId);
      }
    });
  }

  setStatusFilter(status: string): void {
    this.statusFilter.set(status);
    void this.loadAll();
  }

  onSearchInput(event: Event): void {
    const target = event.target as HTMLInputElement | null;
    this.searchFilter.set(target?.value ?? '');
    void this.loadAll();
  }

  async loadAll(): Promise<void> {
    try {
      const [defs, list] = await Promise.all([
        this.studio.backend().listDefinitions({ type: 'statechart', includeDeprecated: false }),
        this.studio.backend().listEntities({
          status: this.statusFilter() === 'all' ? undefined : this.statusFilter(),
          filter: this.searchFilter().trim() || undefined,
        }),
      ]);
      this.statechartDefs.set(defs);
      this.entities.set(list);
      const curId = this.selectedEntity()?.id;
      const targetId = (curId && list.some((e) => e.id === curId) ? curId : list[0]?.id) ?? null;
      if (targetId) await this.selectEntity(targetId);
      else {
        this.selectedEntity.set(null);
        this.selectedChildSummary.set(null);
      }
    } catch (err) {
      this.studio.notify('error', 'Failed to load entities', err instanceof Error ? err.message : String(err));
    }
  }

  async selectEntity(id: string): Promise<void> {
    try {
      const backend = this.studio.backend();
      const [ent, trans, runs, childSummary] = await Promise.all([
        backend.getEntity(id),
        backend.getEntityTransitions(id),
        backend.listTrackedRuns(),
        backend.getEntityChildrenSummary(id).catch(() => null),
      ]);
      this.selectedEntity.set(ent);
      this.selectedChildSummary.set(childSummary);
      this.transitions.set(trans);
      this.activeRun.set(runs.find((r) => r.parentEntityId === ent.id && r.status === 'Runnable') ?? null);
      this.studio.hostCallbacks?.onEntitySelected?.(ent.id, ent.entityType);

      try {
        const defDetail = await backend.getDefinitionVersion(ent.definitionId, ent.definitionVersion);
        const sc = JSON.parse(defDetail.text) as StatechartDefinitionModel;
        this.pinnedStatechart.set(sc);
        this.pinnedLayout.set(layoutStatechartGraph(sc, {}, true));
      } catch {
        this.pinnedStatechart.set(null);
      }
    } catch (err) {
      this.studio.notify('error', `Failed to load entity ${id}`, err instanceof Error ? err.message : String(err));
    }
  }

  async createEntity(model: CreateEntityModel): Promise<void> {
    try {
      const data = JSON.parse(model.dataJson) as Record<string, unknown>;
      const created = await this.studio.backend().createEntity({
        id: model.id.trim(),
        definitionId: model.definitionId,
        parentId: model.parentId?.trim() || null,
        data,
      });
      await this.loadAll();
      await this.selectEntity(created.id);
      this.studio.notify('success', `201 Created — ${created.id}`, `Pinned to ${created.definitionId}@v${created.definitionVersion}.`);
    } catch (err) {
      this.studio.notify('error', 'Create entity failed', err instanceof Error ? err.message : String(err));
    }
  }

  mintCommandKey(): void {
    this.commandSeed.update((cur) => ({ ...cur, commandId: mintKey('cmd') }));
  }

  replayLastCommand(): void {
    const prev = this.lastSubmittedCommand();
    if (!prev) return;
    this.commandSeed.set({ ...prev });
    this.studio.notify('info', 'Loaded previous commandId', 'Resubmit unchanged for idempotent replay, or edit payload to test 409 Conflict.');
  }

  async submitCommand(model: SubmitCommandModel): Promise<void> {
    const ent = this.selectedEntity();
    if (!ent) return;
    try {
      const payload = JSON.parse(model.payloadJson || '{}') as Record<string, unknown>;
      const receipt = await this.studio.backend().submitCommand(ent.id, {
        commandId: model.commandId.trim(),
        event: model.event.trim(),
        payload,
      });
      this.lastSubmittedCommand.set({ ...model });
      this.commandSeed.set({ commandId: mintKey('cmd'), event: '', payloadJson: '{}' });
      await this.loadAll();
      await this.selectEntity(ent.id);
      this.studio.notify(
        receipt.status === 'applied' ? 'success' : 'warning',
        `202 Accepted — ${receipt.status}`,
        receipt.detail ?? `Receipt ${receipt.commandId}`,
      );
    } catch (err) {
      this.studio.notify('error', 'Command rejected', err instanceof Error ? err.message : String(err));
    }
  }

  openActiveRun(): void {
    const run = this.activeRun();
    if (!run) return;
    this.studio.focusRunId.set(run.instanceId);
    const target = this.studio.basePath ? `${this.studio.basePath}/runs` : '/runs';
    if (this.studio.hostCallbacks?.navigate) this.studio.hostCallbacks.navigate(target);
    else void this.router.navigate([target]);
  }
}
