import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  type CreateStatechartModel,
  type DefinitionSummaryModel,
  type EditorViewMode,
  type LayoutMap,
  type StatechartDefinitionModel,
  StudioService,
  layoutStatechartGraph,
  simpleContentHash,
  simulateStatechartEvent,
  validateStatechart,
} from '../core';
import { PreferencesService } from '../preferences/preferences.service';

@Injectable()
export class StatechartsViewModel {
  private readonly studio = inject(StudioService);
  private readonly prefs = inject(PreferencesService);
  private readonly router = inject(Router);

  readonly isDark = computed(() => this.prefs.isDark());
  readonly canPublish = computed(() => this.studio.hasScope('definitions:publish'));
  readonly discoveryWorkflows = computed(() => this.studio.discoveryWorkflows());

  readonly catalog = signal<DefinitionSummaryModel[]>([]);
  readonly searchQuery = signal('');
  readonly includeDeprecated = signal(false);

  readonly selectedId = signal('');
  readonly currentVersion = signal(1);
  readonly publishedSnapshot = signal('{}');
  readonly publishedHash = signal('');

  readonly definition = signal<StatechartDefinitionModel>({
    entityType: 'item',
    version: 1,
    initial: 'open',
    states: { open: { on: {} } },
  });
  readonly layout = signal<LayoutMap>({});
  readonly selectedStateName = signal<string | null>(null);
  readonly viewMode = signal<EditorViewMode>('split');
  readonly inspectorTab = signal<'state' | 'schema' | 'simulate'>('state');

  readonly rawText = signal('{}');
  readonly rawParseError = signal<string | null>(null);

  readonly simState = signal('open');
  readonly simOverlay = signal(false);
  readonly simDataText = signal('{\n  "title": "Sample",\n  "riskTier": "medium",\n  "approvals": 2\n}');
  readonly simLastDetail = signal('');

  readonly filteredCatalog = computed(() => {
    const q = this.searchQuery().toLowerCase().trim();
    return this.catalog().filter((item) => !q || item.id.toLowerCase().includes(q));
  });

  readonly stateNames = computed(() => Object.keys(this.definition().states ?? {}));

  readonly selectedStateDef = computed(() => {
    const name = this.selectedStateName();
    return name ? (this.definition().states[name] ?? null) : null;
  });

  readonly linkedWorkflow = computed(() => {
    const act = this.selectedStateDef()?.activity;
    return act ? (this.discoveryWorkflows().find((w) => w.id === act) ?? null) : null;
  });

  readonly transitionEntries = computed(() => {
    const sDef = this.selectedStateDef();
    if (!sDef) return [];
    return Object.entries(sDef.on ?? {}).map(([event, transitions]) => ({ event, transitions }));
  });

  readonly schemaProps = computed(() => {
    const props = this.definition().dataSchema?.properties ?? {};
    return Object.entries(props).map(([name, spec]) => ({ name, type: spec.type ?? 'any' }));
  });

  readonly simAvailableEvents = computed(() => {
    const sDef = this.definition().states[this.simState()];
    return Object.keys(sDef?.on ?? {});
  });

  readonly diagnostics = computed(() => {
    const knownWorkflowIds = new Set(this.discoveryWorkflows().map((w) => w.id));
    return validateStatechart(this.definition(), this.rawText(), { knownWorkflowIds });
  });

  readonly errorCount = computed(() => this.diagnostics().filter((d) => d.severity === 'error').length);
  readonly warningCount = computed(() => this.diagnostics().filter((d) => d.severity === 'warning').length);
  readonly isDirty = computed(() => simpleContentHash(this.rawText()) !== this.publishedHash());

  constructor() {
    effect(() => {
      const _backend = this.studio.backend();
      void this.loadCatalog();
    });
  }

  async loadCatalog(): Promise<void> {
    try {
      const list = await this.studio.backend().listDefinitions({
        type: 'statechart',
        includeDeprecated: this.includeDeprecated(),
      });
      this.catalog.set(list);
      if (list.length > 0 && (!this.selectedId() || !list.some((x) => x.id === this.selectedId()))) {
        await this.openDefinition(list[0].id, list[0].version);
      }
    } catch (err) {
      this.studio.notify('error', 'Failed to load statecharts', err instanceof Error ? err.message : String(err));
    }
  }

  async openDefinition(id: string, version: number): Promise<void> {
    try {
      const detail = await this.studio.backend().getDefinitionVersion(id, version);
      const parsed = JSON.parse(detail.text) as StatechartDefinitionModel;
      const formatted = JSON.stringify(parsed, null, 2);
      this.selectedId.set(detail.id);
      this.currentVersion.set(detail.version);
      this.publishedSnapshot.set(formatted);
      this.publishedHash.set(simpleContentHash(formatted));
      this.definition.set(parsed);
      this.rawText.set(formatted);
      this.rawParseError.set(null);
      this.layout.set(layoutStatechartGraph(parsed, {}, true));
      this.selectedStateName.set(parsed.initial || Object.keys(parsed.states)[0] || null);
      this.simState.set(parsed.initial);
      this.simLastDetail.set('');
    } catch (err) {
      this.studio.notify('error', `Failed to open ${id}`, err instanceof Error ? err.message : String(err));
    }
  }

  private mutate(fn: (draft: StatechartDefinitionModel) => void): void {
    const clone = structuredClone(this.definition());
    fn(clone);
    const formatted = JSON.stringify(clone, null, 2);
    this.definition.set(clone);
    this.rawText.set(formatted);
    this.rawParseError.set(null);
    this.layout.set(layoutStatechartGraph(clone, this.layout(), false));
  }

  onRawChange(text: string): void {
    this.rawText.set(text);
    try {
      const parsed = JSON.parse(text) as StatechartDefinitionModel;
      if (!parsed || typeof parsed.states !== 'object') {
        throw new Error('Missing "states" object.');
      }
      this.definition.set(parsed);
      this.rawParseError.set(null);
      this.layout.set(layoutStatechartGraph(parsed, this.layout(), false));
    } catch (err) {
      this.rawParseError.set(err instanceof Error ? err.message : 'Invalid JSON');
    }
  }

  onCanvasConnect(ev: { from: string; to: string }): void {
    const eventName = `${ev.from}.to_${ev.to}`;
    this.mutate((d) => {
      const s = d.states[ev.from];
      if (!s) return;
      s.on ??= {};
      s.on[eventName] ??= [];
      s.on[eventName].push({ to: ev.to });
    });
    this.selectedStateName.set(ev.from);
    this.studio.notify('success', 'Transition connected', `${ev.from} --[${eventName}]--> ${ev.to}`);
  }

  addState(): void {
    const name = `state_${this.stateNames().length + 1}`;
    this.mutate((d) => {
      d.states[name] = { on: {} };
    });
    this.selectedStateName.set(name);
  }

  autoLayout(): void {
    this.layout.set(layoutStatechartGraph(this.definition(), {}, true));
  }

  setInitial(name: string): void {
    this.mutate((d) => {
      d.initial = name;
    });
  }

  deleteState(name: string): void {
    this.mutate((d) => {
      delete d.states[name];
      for (const s of Object.values(d.states)) {
        for (const [ev, list] of Object.entries(s.on ?? {})) {
          s.on[ev] = list.filter((t) => t.to !== name);
          if (s.on[ev].length === 0) delete s.on[ev];
        }
      }
      const rem = Object.keys(d.states);
      if (d.initial === name && rem.length) d.initial = rem[0];
    });
    this.selectedStateName.set(this.stateNames()[0] ?? null);
  }

  toggleTerminal(checked: boolean): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      if (checked) d.states[name].terminal = true;
      else delete d.states[name].terminal;
    });
  }

  setActivity(workflowId: string): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      if (workflowId && workflowId !== '__none__') d.states[name].activity = workflowId;
      else delete d.states[name].activity;
    });
  }

  wireEmittedEvent(evName: string): void {
    const name = this.selectedStateName();
    if (!name) return;
    const fallback = this.stateNames().find((n) => n !== name) ?? name;
    this.mutate((d) => {
      d.states[name].on ??= {};
      if (!d.states[name].on[evName]) d.states[name].on[evName] = [{ to: fallback }];
    });
  }

  toggleDeadline(enabled: boolean): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      if (enabled) d.states[name].deadline = { after: 'PT1H', emit: `${name}.timed_out` };
      else delete d.states[name].deadline;
    });
  }

  updateDeadline(field: 'after' | 'emit', val: string): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      if (d.states[name].deadline) d.states[name].deadline![field] = val.trim();
    });
  }

  addTransition(): void {
    const name = this.selectedStateName();
    if (!name) return;
    const fallback = this.stateNames().find((n) => n !== name) ?? name;
    this.mutate((d) => {
      d.states[name].on ??= {};
      const key = `event.${Object.keys(d.states[name].on).length + 1}`;
      d.states[name].on[key] = [{ to: fallback }];
    });
  }

  updateTransition(ev: string, idx: number, field: 'to' | 'when', val: string): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      const tr = d.states[name].on[ev]?.[idx];
      if (!tr) return;
      if (field === 'when') {
        if (val.trim()) tr.when = val.trim();
        else delete tr.when;
      } else {
        tr.to = val;
      }
    });
  }

  removeTransition(ev: string, idx: number): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      const list = d.states[name].on[ev];
      if (!list) return;
      list.splice(idx, 1);
      if (list.length === 0) delete d.states[name].on[ev];
    });
  }

  addSchemaField(): void {
    const idx = this.schemaProps().length + 1;
    this.mutate((d) => {
      d.dataSchema ??= { type: 'object', properties: {}, required: [] };
      d.dataSchema.properties ??= {};
      d.dataSchema.properties[`field_${idx}`] = { type: 'string' };
    });
  }

  removeSchemaField(prop: string): void {
    this.mutate((d) => {
      if (d.dataSchema?.properties) delete d.dataSchema.properties[prop];
      if (d.dataSchema?.required) d.dataSchema.required = d.dataSchema.required.filter((r) => r !== prop);
    });
  }

  resetSim(): void {
    this.simState.set(this.definition().initial);
    this.simLastDetail.set('');
  }

  fireSimEvent(ev: string): void {
    try {
      const data = JSON.parse(this.simDataText() || '{}') as Record<string, unknown>;
      const res = simulateStatechartEvent(this.definition(), this.simState(), data, ev);
      this.simState.set(res.to);
      this.simOverlay.set(true);
      this.simLastDetail.set(`${res.status}: ${res.detail}`);
    } catch (err) {
      this.studio.notify('error', 'Invalid simulator JSON', err instanceof Error ? err.message : String(err));
    }
  }

  async createDefinition(model: CreateStatechartModel): Promise<void> {
    const def: StatechartDefinitionModel = {
      entityType: model.entityType.trim(),
      version: 1,
      metadata: {
        displayName: model.displayName.trim(),
        description: `${model.displayName.trim()} statechart definition`,
        category: 'General',
      },
      dataSchema: { type: 'object', properties: { title: { type: 'string' } }, required: ['title'] },
      initial: 'open',
      states: {
        open: { on: { 'item.resolved': [{ to: 'resolved' }] } },
        resolved: { terminal: true, on: {} },
      },
    };
    const text = JSON.stringify(def, null, 2);
    try {
      const res = await this.studio.backend().publishDefinition({
        id: model.id.trim(),
        kind: 'Statechart',
        text,
      });
      await this.loadCatalog();
      await this.openDefinition(res.definition.id, res.definition.version);
      this.studio.notify('success', `Published ${res.definition.id}@v${res.definition.version}`);
    } catch (err) {
      this.studio.notify('error', 'Failed to create statechart', err instanceof Error ? err.message : String(err));
    }
  }

  async publishCurrent(): Promise<void> {
    if (this.rawParseError()) {
      this.studio.notify('error', 'Fix JSON syntax error in Monaco first.');
      return;
    }
    if (this.errorCount() > 0) {
      this.studio.notify('error', 'Validation failed (400)', this.diagnostics()[0].message);
      return;
    }
    try {
      const res = await this.studio.backend().publishDefinition({
        id: this.selectedId(),
        kind: 'Statechart',
        text: this.rawText(),
      });
      this.currentVersion.set(res.definition.version);
      this.publishedSnapshot.set(this.rawText());
      this.publishedHash.set(simpleContentHash(this.rawText()));
      this.studio.hostCallbacks?.onDefinitionPublished?.(res.definition.id, res.definition.version, 'Statechart');
      await this.loadCatalog();
      this.studio.notify(
        res.created ? 'success' : 'info',
        res.created
          ? `201 Created — ${res.definition.id}@v${res.definition.version}`
          : `200 OK — Identical content (${res.definition.id}@v${res.definition.version})`,
      );
    } catch (err) {
      this.studio.notify('error', 'Publish failed', err instanceof Error ? err.message : String(err));
    }
  }

  async deprecateCurrent(): Promise<void> {
    try {
      await this.studio.backend().deprecateDefinition(this.selectedId(), this.currentVersion());
      await this.loadCatalog();
      this.studio.notify('warning', `Deprecated ${this.selectedId()}@v${this.currentVersion()}`, 'Pinned entities keep running this version.');
    } catch (err) {
      this.studio.notify('error', 'Deprecate failed', err instanceof Error ? err.message : String(err));
    }
  }

  openWorkflow(workflowId: string): void {
    this.studio.focusWorkflowId.set(workflowId);
    const target = this.studio.basePath ? `${this.studio.basePath}/workflows` : '/workflows';
    if (this.studio.hostCallbacks?.navigate) this.studio.hostCallbacks.navigate(target);
    else void this.router.navigate([target]);
  }
}
