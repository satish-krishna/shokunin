import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import type { StatechartEdgeReassignEvent, StatechartEdgeRef } from '@shokunin/ui/flow';
import {
  type DefinitionSummaryModel,
  type EditorViewMode,
  type LayoutMap,
  type SchemaFormField,
  type StatechartDefinitionModel,
  type StudioLocalDraft,
  StudioService,
  buildDefaultDataFromSchema,
  coerceSchemaFieldValue,
  extractSchemaFormFields,
  getLocalDraft,
  layoutStatechartGraph,
  listLocalDrafts,
  removeLocalDraft,
  renameLocalDraft,
  saveLocalDraft,
  simpleContentHash,
  simulateStatechartEvent,
  slugifyIdentifier,
  validateStatechart,
} from '../core';
import { PreferencesService } from '../preferences/preferences.service';

const MAX_HISTORY = 50;

export const SCHEMA_FIELD_TYPES = ['string', 'number', 'integer', 'boolean', 'object', 'array'] as const;

@Injectable()
export class StatechartsViewModel {
  private readonly studio = inject(StudioService);
  private readonly prefs = inject(PreferencesService);
  private readonly router = inject(Router);

  private readonly undoStack = signal<StatechartDefinitionModel[]>([]);
  private readonly redoStack = signal<StatechartDefinitionModel[]>([]);

  readonly isDark = computed(() => this.prefs.isDark());
  readonly canPublish = computed(() => this.studio.hasScope('definitions:publish'));
  readonly discoveryWorkflows = computed(() => this.studio.discoveryWorkflows());
  readonly templates = computed(() => this.studio.statechartTemplates());
  readonly schemaFieldTypes = SCHEMA_FIELD_TYPES;

  readonly canUndo = computed(() => this.undoStack().length > 0);
  readonly canRedo = computed(() => this.redoStack().length > 0);

  readonly catalog = signal<DefinitionSummaryModel[]>([]);
  readonly localDrafts = signal<StudioLocalDraft[]>([]);
  readonly searchQuery = signal('');
  readonly includeDeprecated = signal(false);
  readonly catalogCollapsed = signal(false);

  readonly selectedId = signal('');
  readonly currentVersion = signal(1);
  readonly isNewDraft = signal(false);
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
  readonly selectedEdge = signal<StatechartEdgeRef | null>(null);
  readonly viewMode = signal<EditorViewMode>('guided');
  readonly guidedStep = signal(0);
  readonly guidedPreviewTab = signal<'diagram' | 'simulate' | 'json'>('diagram');
  readonly mobileGuidedPane = signal<'form' | 'preview' | 'raw'>('form');
  readonly inspectorTab = signal<'state' | 'metadata' | 'schema' | 'simulate'>('state');

  readonly rawText = signal('{}');
  readonly rawParseError = signal<string | null>(null);

  readonly simState = signal('open');
  readonly simOverlay = signal(false);
  readonly simDataText = signal('{}');
  readonly simLastDetail = signal('');

  readonly filteredCatalog = computed(() => {
    const q = this.searchQuery().toLowerCase().trim();
    return this.catalog().filter((item) => !q || item.id.toLowerCase().includes(q));
  });

  readonly filteredDrafts = computed(() => {
    const q = this.searchQuery().toLowerCase().trim();
    return this.localDrafts().filter(
      (d) =>
        !q ||
        d.id.toLowerCase().includes(q) ||
        d.displayName.toLowerCase().includes(q),
    );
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

  readonly deadlineNeedsHandler = computed(() => {
    const sDef = this.selectedStateDef();
    if (!sDef?.deadline?.emit?.trim()) return false;
    return !sDef.on?.[sDef.deadline.emit];
  });

  readonly transitionEntries = computed(() => {
    const sDef = this.selectedStateDef();
    if (!sDef) return [];
    return Object.entries(sDef.on ?? {}).map(([event, transitions]) => ({ event, transitions }));
  });

  readonly tagsText = computed(() => (this.definition().metadata?.tags ?? []).join(', '));

  readonly schemaProps = computed(() => {
    const props = this.definition().dataSchema?.properties ?? {};
    const req = new Set(this.definition().dataSchema?.required ?? []);
    return Object.entries(props).map(([name, spec]) => ({
      name,
      type: spec.type ?? 'string',
      required: req.has(name),
      description: spec.description ?? '',
      enumText: (spec.enum ?? []).join(', '),
    }));
  });

  readonly simSchemaFields = computed(() => extractSchemaFormFields(this.definition().dataSchema));

  readonly simDataMap = computed<Record<string, unknown>>(() => {
    try {
      const parsed = JSON.parse(this.simDataText() || '{}') as unknown;
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        return parsed as Record<string, unknown>;
      }
    } catch {
      // ignore invalid JSON while editing
    }
    return buildDefaultDataFromSchema(this.definition().dataSchema);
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
  readonly isDirty = computed(
    () => this.isNewDraft() || simpleContentHash(this.rawText()) !== this.publishedHash(),
  );

  constructor() {
    effect(() => {
      const _backend = this.studio.backend();
      this.refreshLocalDrafts();
      void this.loadCatalog();
    });
  }

  toggleCatalog(): void {
    this.catalogCollapsed.update((v) => !v);
  }

  private refreshLocalDrafts(): void {
    this.localDrafts.set(listLocalDrafts('statechart', this.studio.draftNamespace()));
  }

  private persistCurrentDraft(formatted: string, def: StatechartDefinitionModel): void {
    const id = this.selectedId().trim();
    if (!id) return;
    const ns = this.studio.draftNamespace();
    if (this.isNewDraft() || simpleContentHash(formatted) !== this.publishedHash()) {
      const updated = saveLocalDraft('statechart', ns, {
        id,
        isNew: this.isNewDraft(),
        baseVersion: this.isNewDraft() ? null : this.currentVersion(),
        displayName: def.metadata?.displayName?.trim() || id,
        text: formatted,
      });
      this.localDrafts.set(updated);
    } else {
      this.localDrafts.set(removeLocalDraft('statechart', ns, id));
    }
  }

  async loadCatalog(): Promise<void> {
    try {
      this.refreshLocalDrafts();
      const list = await this.studio.backend().listDefinitions({
        type: 'statechart',
        includeDeprecated: this.includeDeprecated(),
      });
      this.catalog.set(list);
      const curId = this.selectedId();
      const hasCurrentDraft = curId && this.localDrafts().some((d) => d.id === curId);
      if (this.isNewDraft() && hasCurrentDraft) {
        return;
      }
      if (list.length > 0 && (!curId || !list.some((x) => x.id === curId))) {
        await this.openDefinition(list[0].id, list[0].version);
      } else if (list.length === 0 && this.localDrafts().length > 0 && !curId) {
        this.openLocalDraft(this.localDrafts()[0].id);
      }
    } catch (err) {
      this.studio.notify('error', 'Failed to load statecharts', err instanceof Error ? err.message : String(err));
    }
  }

  async openDefinition(id: string, version: number): Promise<void> {
    try {
      const detail = await this.studio.backend().getDefinitionVersion(id, version);
      const publishedParsed = JSON.parse(detail.text) as StatechartDefinitionModel;
      const publishedFormatted = JSON.stringify(publishedParsed, null, 2);

      const savedDraft = getLocalDraft('statechart', this.studio.draftNamespace(), detail.id);
      let activeDef = publishedParsed;
      let activeFormatted = publishedFormatted;
      if (savedDraft && !savedDraft.isNew) {
        try {
          activeDef = JSON.parse(savedDraft.text) as StatechartDefinitionModel;
          activeFormatted = JSON.stringify(activeDef, null, 2);
        } catch {
          // fallback to published snapshot
        }
      }

      this.selectedId.set(detail.id);
      this.currentVersion.set(detail.version);
      this.isNewDraft.set(false);
      this.publishedSnapshot.set(publishedFormatted);
      this.publishedHash.set(simpleContentHash(publishedFormatted));
      this.definition.set(activeDef);
      this.rawText.set(activeFormatted);
      this.rawParseError.set(null);
      this.layout.set(layoutStatechartGraph(activeDef, {}, true));
      this.selectedStateName.set(activeDef.initial || Object.keys(activeDef.states)[0] || null);
      this.selectedEdge.set(null);
      this.simState.set(activeDef.initial);
      this.simDataText.set(JSON.stringify(buildDefaultDataFromSchema(activeDef.dataSchema), null, 2));
      this.simLastDetail.set('');
      this.undoStack.set([]);
      this.redoStack.set([]);
    } catch (err) {
      this.studio.notify('error', `Failed to open ${id}`, err instanceof Error ? err.message : String(err));
    }
  }

  openLocalDraft(id: string): void {
    const draft = getLocalDraft('statechart', this.studio.draftNamespace(), id);
    if (!draft) return;
    if (!draft.isNew && draft.baseVersion !== null) {
      void this.openDefinition(draft.id, draft.baseVersion);
      return;
    }
    try {
      const parsed = JSON.parse(draft.text) as StatechartDefinitionModel;
      const formatted = JSON.stringify(parsed, null, 2);
      this.selectedId.set(draft.id);
      this.currentVersion.set(1);
      this.isNewDraft.set(true);
      this.publishedSnapshot.set('{}');
      this.publishedHash.set('');
      this.definition.set(parsed);
      this.rawText.set(formatted);
      this.rawParseError.set(null);
      this.layout.set(layoutStatechartGraph(parsed, {}, true));
      this.selectedStateName.set(parsed.initial || Object.keys(parsed.states)[0] || null);
      this.selectedEdge.set(null);
      this.simState.set(parsed.initial);
      this.simDataText.set(JSON.stringify(buildDefaultDataFromSchema(parsed.dataSchema), null, 2));
      this.simLastDetail.set('');
      this.undoStack.set([]);
      this.redoStack.set([]);
    } catch (err) {
      this.studio.notify('error', `Failed to open draft ${id}`, err instanceof Error ? err.message : String(err));
    }
  }

  startNewDraft(templateId?: string): void {
    const allTemplates = this.templates();
    const chosen =
      (templateId ? allTemplates.find((t) => t.id === templateId) : allTemplates[0]) ??
      allTemplates[0];
    const seeded = chosen.create();
    const taken = new Set([
      ...this.catalog().map((c) => c.id),
      ...this.localDrafts().map((d) => d.id),
    ]);
    let candidateId = seeded.id;
    let n = 2;
    while (taken.has(candidateId)) {
      candidateId = `${seeded.id}-${n}`;
      n++;
    }
    const formatted = JSON.stringify(seeded.definition, null, 2);
    this.selectedId.set(candidateId);
    this.currentVersion.set(1);
    this.isNewDraft.set(true);
    this.publishedSnapshot.set('{}');
    this.publishedHash.set('');
    this.definition.set(seeded.definition);
    this.rawText.set(formatted);
    this.rawParseError.set(null);
    this.layout.set(layoutStatechartGraph(seeded.definition, {}, true));
    this.selectedStateName.set(seeded.definition.initial || Object.keys(seeded.definition.states)[0] || null);
    this.selectedEdge.set(null);
    this.simState.set(seeded.definition.initial);
    this.simDataText.set(JSON.stringify(buildDefaultDataFromSchema(seeded.definition.dataSchema), null, 2));
    this.simLastDetail.set('');
    this.undoStack.set([]);
    this.redoStack.set([]);
    this.viewMode.set('guided');
    this.guidedStep.set(0);
    this.mobileGuidedPane.set('form');
    this.persistCurrentDraft(formatted, seeded.definition);
  }

  applyGuidedTemplate(templateId: string): void {
    const chosen = this.templates().find((t) => t.id === templateId);
    if (!chosen) return;
    const seeded = chosen.create();
    const oldId = this.selectedId();
    const taken = new Set([
      ...this.catalog().map((c) => c.id),
      ...this.localDrafts().filter((d) => d.id !== oldId).map((d) => d.id),
    ]);
    let nextId = seeded.id;
    let n = 2;
    while (taken.has(nextId)) {
      nextId = `${seeded.id}-${n}`;
      n++;
    }
    if (this.isNewDraft() && oldId && oldId !== nextId) {
      this.localDrafts.set(renameLocalDraft('statechart', this.studio.draftNamespace(), oldId, nextId));
      this.selectedId.set(nextId);
    }
    this.undoStack.update((stack) => [...stack.slice(-(MAX_HISTORY - 1)), structuredClone(this.definition())]);
    this.redoStack.set([]);
    this.applyDefinition(seeded.definition, layoutStatechartGraph(seeded.definition, {}, true));
    this.simState.set(seeded.definition.initial);
    this.simDataText.set(JSON.stringify(buildDefaultDataFromSchema(seeded.definition.dataSchema), null, 2));
    this.studio.notify('info', `Loaded "${chosen.name}" blueprint into draft.`);
  }

  updateDraftId(rawId: string): void {
    if (!this.isNewDraft()) return;
    const nextId = slugifyIdentifier(rawId, '');
    const oldId = this.selectedId();
    if (!nextId || nextId === oldId) return;
    this.localDrafts.set(renameLocalDraft('statechart', this.studio.draftNamespace(), oldId, nextId));
    this.selectedId.set(nextId);
    this.persistCurrentDraft(this.rawText(), this.definition());
  }

  onGuidedDefinitionChange(next: StatechartDefinitionModel): void {
    const prev = structuredClone(this.definition());
    this.undoStack.update((stack) => [...stack.slice(-(MAX_HISTORY - 1)), prev]);
    this.redoStack.set([]);
    this.applyDefinition(next);
    if (!next.states[this.simState()]) {
      this.simState.set(next.initial || Object.keys(next.states)[0] || '');
    }
  }

  async discardLocalDraft(id: string): Promise<void> {
    const ns = this.studio.draftNamespace();
    const draft = getLocalDraft('statechart', ns, id);
    this.localDrafts.set(removeLocalDraft('statechart', ns, id));
    if (this.selectedId() === id) {
      if (draft && !draft.isNew && draft.baseVersion !== null) {
        await this.openDefinition(id, draft.baseVersion);
      } else if (this.catalog().length > 0) {
        await this.openDefinition(this.catalog()[0].id, this.catalog()[0].version);
      } else if (this.localDrafts().length > 0) {
        this.openLocalDraft(this.localDrafts()[0].id);
      }
    }
    this.studio.notify('info', `Discarded local draft "${id}".`);
  }

  private applyDefinition(next: StatechartDefinitionModel, layoutOverride?: LayoutMap): void {
    const formatted = JSON.stringify(next, null, 2);
    this.definition.set(next);
    this.rawText.set(formatted);
    this.rawParseError.set(null);
    this.layout.set(layoutStatechartGraph(next, layoutOverride ?? this.layout(), false));
    this.persistCurrentDraft(formatted, next);
  }

  private mutate(fn: (draft: StatechartDefinitionModel) => void, layoutOverride?: LayoutMap): void {
    const prev = structuredClone(this.definition());
    const clone = structuredClone(prev);
    fn(clone);
    this.undoStack.update((stack) => [...stack.slice(-(MAX_HISTORY - 1)), prev]);
    this.redoStack.set([]);
    this.applyDefinition(clone, layoutOverride);
  }

  undo(): void {
    const stack = this.undoStack();
    if (stack.length === 0) return;
    const prev = stack[stack.length - 1];
    this.undoStack.set(stack.slice(0, -1));
    this.redoStack.update((r) => [...r.slice(-(MAX_HISTORY - 1)), structuredClone(this.definition())]);
    this.applyDefinition(prev);
    const states = Object.keys(prev.states ?? {});
    if (!this.selectedStateName() || !prev.states[this.selectedStateName()!]) {
      this.selectedStateName.set(prev.initial || states[0] || null);
    }
    this.selectedEdge.set(null);
  }

  redo(): void {
    const stack = this.redoStack();
    if (stack.length === 0) return;
    const next = stack[stack.length - 1];
    this.redoStack.set(stack.slice(0, -1));
    this.undoStack.update((u) => [...u.slice(-(MAX_HISTORY - 1)), structuredClone(this.definition())]);
    this.applyDefinition(next);
    const states = Object.keys(next.states ?? {});
    if (!this.selectedStateName() || !next.states[this.selectedStateName()!]) {
      this.selectedStateName.set(next.initial || states[0] || null);
    }
    this.selectedEdge.set(null);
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
      this.persistCurrentDraft(text, parsed);
    } catch (err) {
      this.rawParseError.set(err instanceof Error ? err.message : 'Invalid JSON');
    }
  }

  onSelectState(name: string): void {
    this.selectedStateName.set(name);
    this.inspectorTab.set('state');
  }

  onSelectEdge(edge: StatechartEdgeRef | null): void {
    this.selectedEdge.set(edge);
    if (edge) {
      this.selectedStateName.set(edge.from);
      this.inspectorTab.set('state');
    }
  }

  onCanvasConnect(ev: StatechartEdgeRef): void {
    const baseName = `${ev.from}.to_${ev.to}`;
    let eventName = baseName;
    const existingOn = this.definition().states[ev.from]?.on ?? {};
    if (existingOn[eventName]?.some((tr) => tr.to === ev.to)) {
      let n = 2;
      while (existingOn[`${baseName}_${n}`]) n++;
      eventName = `${baseName}_${n}`;
    }
    this.mutate((d) => {
      const s = d.states[ev.from];
      if (!s) return;
      s.on ??= {};
      s.on[eventName] ??= [];
      s.on[eventName].push({ to: ev.to });
    });
    this.selectedStateName.set(ev.from);
    this.selectedEdge.set({ from: ev.from, to: ev.to });
    this.studio.notify('success', 'Transition connected', `${ev.from} --[${eventName}]--> ${ev.to}`);
  }

  onCanvasReassign(ev: StatechartEdgeReassignEvent): void {
    if (!ev.nextFrom || !ev.nextTo) {
      this.onCanvasDeleteEdge({ from: ev.previousFrom, to: ev.previousTo });
      return;
    }
    const nextFrom = ev.nextFrom;
    const nextTo = ev.nextTo;
    this.mutate((d) => {
      const oldState = d.states[ev.previousFrom];
      const newState = d.states[nextFrom];
      if (!oldState || !newState || !d.states[nextTo]) return;

      if (ev.previousFrom === nextFrom) {
        for (const list of Object.values(oldState.on ?? {})) {
          for (const tr of list) {
            if (tr.to === ev.previousTo) tr.to = nextTo;
          }
        }
      } else {
        newState.on ??= {};
        for (const [eventKey, list] of Object.entries(oldState.on ?? {})) {
          const moving = list.filter((tr) => tr.to === ev.previousTo);
          if (moving.length === 0) continue;
          const remaining = list.filter((tr) => tr.to !== ev.previousTo);
          if (remaining.length === 0) delete oldState.on[eventKey];
          else oldState.on[eventKey] = remaining;

          newState.on[eventKey] ??= [];
          for (const tr of moving) {
            newState.on[eventKey].push({ ...tr, to: nextTo });
          }
        }
      }
    });
    this.selectedStateName.set(nextFrom);
    this.selectedEdge.set({ from: nextFrom, to: nextTo });
    this.studio.notify('success', 'Transition reassigned', `${nextFrom} → ${nextTo}`);
  }

  onCanvasDeleteEdge(ev: StatechartEdgeRef): void {
    this.mutate((d) => {
      const s = d.states[ev.from];
      if (!s?.on) return;
      for (const [eventKey, list] of Object.entries(s.on)) {
        const remaining = list.filter((tr) => tr.to !== ev.to);
        if (remaining.length === 0) delete s.on[eventKey];
        else s.on[eventKey] = remaining;
      }
    });
    this.selectedEdge.set(null);
    this.studio.notify('info', 'Removed transition edge', `${ev.from} → ${ev.to}`);
  }

  addState(): void {
    const existing = new Set(this.stateNames());
    let n = existing.size + 1;
    let name = `state_${n}`;
    while (existing.has(name)) {
      n++;
      name = `state_${n}`;
    }
    this.mutate((d) => {
      d.states[name] = { on: {} };
    });
    this.selectedStateName.set(name);
    this.selectedEdge.set(null);
    this.inspectorTab.set('state');
  }

  renameSelectedState(rawNextName: string): void {
    const oldName = this.selectedStateName();
    const nextName = rawNextName.trim();
    if (!oldName || !nextName || oldName === nextName) return;
    if (this.definition().states[nextName]) {
      this.studio.notify('warning', 'State name already exists', `"${nextName}" is already declared.`);
      return;
    }

    const updatedLayout: LayoutMap = { ...this.layout() };
    if (updatedLayout[oldName]) {
      updatedLayout[nextName] = { ...updatedLayout[oldName] };
      delete updatedLayout[oldName];
    }

    this.mutate((d) => {
      const rebuilt: typeof d.states = {};
      for (const [key, val] of Object.entries(d.states)) {
        rebuilt[key === oldName ? nextName : key] = val;
      }
      d.states = rebuilt;
      if (d.initial === oldName) d.initial = nextName;
      for (const st of Object.values(d.states)) {
        for (const list of Object.values(st.on ?? {})) {
          for (const tr of list) {
            if (tr.to === oldName) tr.to = nextName;
          }
        }
      }
    }, updatedLayout);

    this.selectedStateName.set(nextName);
    if (this.simState() === oldName) this.simState.set(nextName);
    const curEdge = this.selectedEdge();
    if (curEdge) {
      this.selectedEdge.set({
        from: curEdge.from === oldName ? nextName : curEdge.from,
        to: curEdge.to === oldName ? nextName : curEdge.to,
      });
    }
  }

  autoLayout(): void {
    this.layout.set(layoutStatechartGraph(this.definition(), {}, true));
  }

  setInitial(name: string): void {
    if (!this.definition().states[name]) return;
    this.mutate((d) => {
      d.initial = name;
    });
  }

  deleteState(name: string): void {
    if (this.stateNames().length <= 1 || !this.definition().states[name]) return;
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
    if (this.selectedStateName() === name) {
      this.selectedStateName.set(this.stateNames()[0] ?? null);
    }
    this.selectedEdge.set(null);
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

  wireDeadlineEvent(): void {
    const emit = this.selectedStateDef()?.deadline?.emit?.trim();
    if (emit) this.wireEmittedEvent(emit);
  }

  addTransition(): void {
    const name = this.selectedStateName();
    if (!name) return;
    const fallback = this.stateNames().find((n) => n !== name) ?? name;
    this.mutate((d) => {
      d.states[name].on ??= {};
      let n = Object.keys(d.states[name].on).length + 1;
      let key = `event.${n}`;
      while (d.states[name].on[key]) {
        n++;
        key = `event.${n}`;
      }
      d.states[name].on[key] = [{ to: fallback }];
    });
  }

  renameTransitionEvent(oldEvent: string, rawNewEvent: string): void {
    const name = this.selectedStateName();
    const newEvent = rawNewEvent.trim();
    if (!name || !newEvent || oldEvent === newEvent) return;
    this.mutate((d) => {
      const onMap = d.states[name]?.on;
      if (!onMap || !onMap[oldEvent]) return;
      const rebuilt: typeof onMap = {};
      for (const [k, list] of Object.entries(onMap)) {
        if (k === oldEvent) {
          rebuilt[newEvent] = [...(rebuilt[newEvent] ?? []), ...list];
        } else if (k === newEvent) {
          rebuilt[newEvent] = [...list, ...(rebuilt[newEvent] ?? [])];
        } else {
          rebuilt[k] = list;
        }
      }
      d.states[name].on = rebuilt;
    });
  }

  addTransitionBranch(ev: string): void {
    const name = this.selectedStateName();
    if (!name) return;
    const fallback = this.stateNames().find((n) => n !== name) ?? name;
    this.mutate((d) => {
      d.states[name].on ??= {};
      d.states[name].on[ev] ??= [];
      d.states[name].on[ev].push({ to: fallback });
    });
  }

  moveTransitionBranch(ev: string, idx: number, delta: -1 | 1): void {
    const name = this.selectedStateName();
    if (!name) return;
    this.mutate((d) => {
      const list = d.states[name]?.on?.[ev];
      if (!list) return;
      const targetIdx = idx + delta;
      if (targetIdx < 0 || targetIdx >= list.length) return;
      const [item] = list.splice(idx, 1);
      list.splice(targetIdx, 0, item);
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

  updateEntityType(val: string): void {
    const clean = val.trim();
    if (!clean) return;
    this.mutate((d) => {
      d.entityType = clean;
    });
  }

  updateVersion(val: string): void {
    const parsed = Number.parseInt(val, 10);
    if (!Number.isFinite(parsed) || parsed < 1) return;
    this.mutate((d) => {
      d.version = parsed;
    });
  }

  updateMetadata(field: 'displayName' | 'description' | 'category', val: string): void {
    this.mutate((d) => {
      d.metadata ??= {};
      const clean = val.trim();
      if (clean) d.metadata[field] = clean;
      else delete d.metadata[field];
    });
  }

  updateTags(csv: string): void {
    const tags = csv
      .split(',')
      .map((t) => t.trim())
      .filter(Boolean);
    this.mutate((d) => {
      d.metadata ??= {};
      if (tags.length > 0) d.metadata.tags = tags;
      else delete d.metadata.tags;
    });
  }

  addSchemaField(): void {
    const existing = new Set(this.schemaProps().map((p) => p.name));
    let idx = existing.size + 1;
    let key = `field_${idx}`;
    while (existing.has(key)) {
      idx++;
      key = `field_${idx}`;
    }
    this.mutate((d) => {
      d.dataSchema ??= { type: 'object', properties: {}, required: [] };
      d.dataSchema.properties ??= {};
      d.dataSchema.properties[key] = { type: 'string' };
    });
  }

  renameSchemaField(oldName: string, rawNewName: string): void {
    const newName = rawNewName.trim();
    if (!newName || oldName === newName) return;
    if (this.definition().dataSchema?.properties?.[newName]) {
      this.studio.notify('warning', 'Schema field exists', `Field "${newName}" is already declared.`);
      return;
    }
    this.mutate((d) => {
      const props = d.dataSchema?.properties;
      if (!props || !props[oldName]) return;
      const rebuilt: typeof props = {};
      for (const [k, v] of Object.entries(props)) {
        rebuilt[k === oldName ? newName : k] = v;
      }
      d.dataSchema!.properties = rebuilt;
      if (d.dataSchema?.required) {
        d.dataSchema.required = d.dataSchema.required.map((r) => (r === oldName ? newName : r));
      }
    });
  }

  updateSchemaFieldType(prop: string, type: string): void {
    this.mutate((d) => {
      const spec = d.dataSchema?.properties?.[prop];
      if (!spec) return;
      spec.type = type;
      if (type !== 'string') delete spec.enum;
    });
  }

  updateSchemaFieldDescription(prop: string, desc: string): void {
    this.mutate((d) => {
      const spec = d.dataSchema?.properties?.[prop];
      if (!spec) return;
      const clean = desc.trim();
      if (clean) spec.description = clean;
      else delete spec.description;
    });
  }

  updateSchemaFieldEnum(prop: string, csv: string): void {
    const values = csv
      .split(',')
      .map((v) => v.trim())
      .filter(Boolean);
    this.mutate((d) => {
      const spec = d.dataSchema?.properties?.[prop];
      if (!spec) return;
      if (values.length > 0) spec.enum = values;
      else delete spec.enum;
    });
  }

  toggleSchemaFieldRequired(prop: string, required: boolean): void {
    this.mutate((d) => {
      d.dataSchema ??= { type: 'object', properties: {}, required: [] };
      const list = new Set(d.dataSchema.required ?? []);
      if (required) list.add(prop);
      else list.delete(prop);
      d.dataSchema.required = Array.from(list);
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

  updateSimField(field: SchemaFormField, raw: string | boolean): void {
    const next = { ...this.simDataMap() };
    const coerced = coerceSchemaFieldValue(field, raw);
    if (coerced === undefined) delete next[field.name];
    else next[field.name] = coerced;
    this.simDataText.set(JSON.stringify(next, null, 2));
  }

  simFieldStringValue(field: SchemaFormField): string {
    const val = this.simDataMap()[field.name];
    if (val === undefined || val === null) return '';
    return field.kind === 'json' && typeof val !== 'string' ? JSON.stringify(val) : String(val);
  }

  simFieldBoolValue(field: SchemaFormField): boolean {
    return Boolean(this.simDataMap()[field.name]);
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
      const id = this.selectedId().trim();
      const res = await this.studio.backend().publishDefinition({
        id,
        kind: 'Statechart',
        text: this.rawText(),
      });
      this.currentVersion.set(res.definition.version);
      this.isNewDraft.set(false);
      this.publishedSnapshot.set(this.rawText());
      this.publishedHash.set(simpleContentHash(this.rawText()));
      this.localDrafts.set(removeLocalDraft('statechart', this.studio.draftNamespace(), id));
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
    if (this.isNewDraft()) return;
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
