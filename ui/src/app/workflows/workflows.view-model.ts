import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import type {
  WorkflowAddChildEvent,
  WorkflowEdgeReassignEvent,
  WorkflowEdgeRef,
} from '@shokunin/ui/flow';
import {
  type DefinitionSummaryModel,
  type EditorViewMode,
  type LayoutMap,
  type StepDefinitionModel,
  type StudioLocalDraft,
  StudioService,
  type WorkflowDefinitionModel,
  getLocalDraft,
  layoutWorkflowGraph,
  listLocalDrafts,
  removeLocalDraft,
  renameLocalDraft,
  saveLocalDraft,
  simpleContentHash,
  slugifyIdentifier,
  validateWorkflow,
} from '../core';
import { PreferencesService } from '../preferences/preferences.service';

const MAX_HISTORY = 50;
const WRITEBACK_CONTAINERS = new Set(['if', 'while']);
const DO_CONTAINER_TYPES = new Set(['foreach', 'if', 'while', 'recur', 'schedule']);
const NO_INPUT_PATH_TYPES = new Set([
  'foreach',
  'if',
  'while',
  'parallel',
  'delay',
  'schedule',
  'recur',
  'waitfor',
  'publishevent',
]);
const NO_OUTPUT_PATH_TYPES = new Set([
  'foreach',
  'if',
  'while',
  'parallel',
  'delay',
  'schedule',
  'recur',
  'publishevent',
]);

export const ON_ERROR_BEHAVIORS = ['retry', 'suspend', 'compensate', 'terminate'] as const;
export const ON_EXHAUSTED_BEHAVIORS = ['suspend', 'terminate', 'compensate'] as const;

export interface SelectedStepContext {
  step: StepDefinitionModel;
  location: 'top' | 'do' | 'branch';
  parentStep: StepDefinitionModel | null;
  parentAllowsWriteBack: boolean;
  index: number;
  siblingCount: number;
  branchIndex: number | null;
}

export interface DiscoveredSchemaField {
  name: string;
  type: string;
  required: boolean;
  enumValues: string[];
  description: string;
}

function extractSchemaFields(schema: Record<string, unknown> | null | undefined): DiscoveredSchemaField[] {
  if (!schema || typeof schema !== 'object') return [];
  const rawProps = schema['properties'];
  if (!rawProps || typeof rawProps !== 'object' || Array.isArray(rawProps)) return [];
  const requiredList = Array.isArray(schema['required'])
    ? schema['required'].filter((v): v is string => typeof v === 'string')
    : [];
  const requiredSet = new Set(requiredList);

  return Object.entries(rawProps as Record<string, unknown>).map(([name, rawSpec]) => {
    const spec = rawSpec && typeof rawSpec === 'object' ? (rawSpec as Record<string, unknown>) : {};
    const typeVal = Array.isArray(spec['type'])
      ? spec['type'].filter((t): t is string => typeof t === 'string').join(' | ')
      : typeof spec['type'] === 'string'
        ? spec['type']
        : 'any';
    const enumValues = Array.isArray(spec['enum']) ? spec['enum'].map((v) => String(v)) : [];
    const description = typeof spec['description'] === 'string' ? spec['description'] : '';
    return {
      name,
      type: typeVal,
      required: requiredSet.has(name),
      enumValues,
      description,
    };
  });
}

function collectAllStepIds(steps: readonly StepDefinitionModel[]): Set<string> {
  const ids = new Set<string>();
  for (const step of steps) {
    if (step.id) ids.add(step.id);
    for (const child of step.do ?? []) {
      if (child.id) ids.add(child.id);
    }
    for (const branch of step.branches ?? []) {
      for (const child of branch) {
        if (child.id) ids.add(child.id);
      }
    }
  }
  return ids;
}

function makeUniqueStepId(steps: readonly StepDefinitionModel[], prefix: string): string {
  const ids = collectAllStepIds(steps);
  const cleanPrefix = prefix.replace(/[^a-z0-9-]/gi, '').slice(0, 12) || 'step';
  let n = ids.size + 1;
  let candidate = `${cleanPrefix}-${n}`;
  while (ids.has(candidate)) {
    n++;
    candidate = `${cleanPrefix}-${n}`;
  }
  return candidate;
}

function findStepContext(steps: readonly StepDefinitionModel[], id: string | null): SelectedStepContext | null {
  if (!steps.length) return null;
  if (id) {
    for (let i = 0; i < steps.length; i++) {
      const top = steps[i];
      if (top.id === id) {
        return {
          step: top,
          location: 'top',
          parentStep: null,
          parentAllowsWriteBack: true,
          index: i,
          siblingCount: steps.length,
          branchIndex: null,
        };
      }
      if (Array.isArray(top.do)) {
        for (let c = 0; c < top.do.length; c++) {
          if (top.do[c].id === id) {
            return {
              step: top.do[c],
              location: 'do',
              parentStep: top,
              parentAllowsWriteBack: WRITEBACK_CONTAINERS.has(top.stepType.toLowerCase()),
              index: c,
              siblingCount: top.do.length,
              branchIndex: null,
            };
          }
        }
      }
      if (Array.isArray(top.branches)) {
        for (let b = 0; b < top.branches.length; b++) {
          const branch = top.branches[b];
          for (let c = 0; c < branch.length; c++) {
            if (branch[c].id === id) {
              return {
                step: branch[c],
                location: 'branch',
                parentStep: top,
                parentAllowsWriteBack: false,
                index: c,
                siblingCount: branch.length,
                branchIndex: b,
              };
            }
          }
        }
      }
    }
  }
  return {
    step: steps[0],
    location: 'top',
    parentStep: null,
    parentAllowsWriteBack: true,
    index: 0,
    siblingCount: steps.length,
    branchIndex: null,
  };
}

function locateMutableStep(steps: StepDefinitionModel[], id: string): StepDefinitionModel | null {
  for (const top of steps) {
    if (top.id === id) return top;
    for (const child of top.do ?? []) {
      if (child.id === id) return child;
    }
    for (const branch of top.branches ?? []) {
      for (const child of branch) {
        if (child.id === id) return child;
      }
    }
  }
  return null;
}

@Injectable()
export class WorkflowsViewModel {
  private readonly studio = inject(StudioService);
  private readonly prefs = inject(PreferencesService);
  private readonly router = inject(Router);

  private readonly undoStack = signal<WorkflowDefinitionModel[]>([]);
  private readonly redoStack = signal<WorkflowDefinitionModel[]>([]);

  readonly isDark = computed(() => this.prefs.isDark());
  readonly canPublish = computed(() => this.studio.hasScope('definitions:publish'));
  readonly discoverySteps = computed(() => this.studio.discoverySteps());
  readonly leafDiscoverySteps = computed(() => this.discoverySteps().filter((s) => !s.capabilities.isContainer));
  readonly templates = computed(() => this.studio.workflowTemplates());
  readonly supportedLanguages = computed(() => this.studio.capabilities().expressionLanguages.supported);
  readonly onErrorBehaviors = ON_ERROR_BEHAVIORS;
  readonly onExhaustedBehaviors = ON_EXHAUSTED_BEHAVIORS;

  readonly canUndo = computed(() => this.undoStack().length > 0);
  readonly canRedo = computed(() => this.redoStack().length > 0);

  readonly catalog = signal<DefinitionSummaryModel[]>([]);
  readonly localDrafts = signal<StudioLocalDraft[]>([]);
  readonly leftTab = signal<'palette' | 'catalog'>('catalog');
  readonly railCollapsed = signal(false);
  readonly paletteQuery = signal('');

  readonly selectedId = signal('');
  readonly currentVersion = signal(1);
  readonly isNewDraft = signal(false);
  readonly publishedSnapshot = signal('{}');
  readonly publishedHash = signal('');

  readonly definition = signal<WorkflowDefinitionModel>({
    id: 'untitled',
    version: 1,
    inputLanguage: 'jsonpath',
    metadata: { displayName: 'Untitled', description: 'Workflow definition', category: 'General', emittedEvents: [] },
    steps: [],
  });
  readonly layout = signal<LayoutMap>({});
  readonly selectedStepId = signal<string | null>(null);
  readonly viewMode = signal<EditorViewMode>('guided');
  readonly guidedStep = signal(0);
  readonly guidedPreviewTab = signal<'diagram' | 'json'>('diagram');
  readonly mobileGuidedPane = signal<'form' | 'preview' | 'raw'>('form');
  readonly inspectorTab = signal<'step' | 'metadata'>('step');

  readonly rawText = signal('{}');
  readonly rawParseError = signal<string | null>(null);
  readonly schemaEditError = signal<string | null>(null);

  readonly filteredPalette = computed(() => {
    const q = this.paletteQuery().toLowerCase().trim();
    return this.discoverySteps().filter(
      (s) =>
        !q ||
        s.displayName.toLowerCase().includes(q) ||
        s.logicalName.toLowerCase().includes(q) ||
        s.category.toLowerCase().includes(q),
    );
  });

  readonly selectedStepContext = computed<SelectedStepContext | null>(() =>
    findStepContext(this.definition().steps ?? [], this.selectedStepId()),
  );

  readonly selectedStep = computed<StepDefinitionModel | null>(() => this.selectedStepContext()?.step ?? null);

  readonly isSelectedChildStep = computed(() => {
    const ctx = this.selectedStepContext();
    return !!ctx && ctx.location !== 'top';
  });

  readonly selectedStepMeta = computed(() => {
    const step = this.selectedStep();
    if (!step) return null;
    return this.discoverySteps().find((d) => d.logicalName.toLowerCase() === step.stepType.toLowerCase()) ?? null;
  });

  readonly selectedStepInputFields = computed<DiscoveredSchemaField[]>(() =>
    extractSchemaFields(this.selectedStepMeta()?.inputSchema),
  );

  readonly selectedStepOutputFields = computed<DiscoveredSchemaField[]>(() =>
    extractSchemaFields(this.selectedStepMeta()?.outputSchema),
  );

  readonly selectedStepTypeLower = computed(() => (this.selectedStep()?.stepType ?? '').toLowerCase());

  readonly selectedStepContainerKind = computed<'none' | 'do' | 'branches'>(() => {
    const step = this.selectedStep();
    if (!step) return 'none';
    const t = step.stepType.toLowerCase();
    if (t === 'parallel' || Array.isArray(step.branches)) return 'branches';
    if (DO_CONTAINER_TYPES.has(t) || Array.isArray(step.do)) return 'do';
    return 'none';
  });

  readonly selectedStepShowsInputPath = computed(() => {
    const step = this.selectedStep();
    if (!step) return false;
    if (step.inputPath) return true;
    const meta = this.selectedStepMeta();
    if (meta) return meta.capabilities.supportsInputPath;
    return !NO_INPUT_PATH_TYPES.has(step.stepType.toLowerCase());
  });

  readonly selectedStepShowsOutputPath = computed(() => {
    const ctx = this.selectedStepContext();
    if (!ctx) return false;
    if (ctx.location !== 'top' && !ctx.parentAllowsWriteBack) return false;
    if (ctx.step.outputPath) return true;
    const meta = this.selectedStepMeta();
    if (meta) return meta.capabilities.supportsOutputPath;
    return !NO_OUTPUT_PATH_TYPES.has(ctx.step.stepType.toLowerCase());
  });

  readonly selectedStepSupportsBranching = computed(() => {
    const ctx = this.selectedStepContext();
    if (!ctx || ctx.location !== 'top') return false;
    const meta = this.selectedStepMeta();
    const hasExisting = !!ctx.step.outcomes && Object.keys(ctx.step.outcomes).length > 0;
    return hasExisting || (meta ? meta.capabilities.supportsOutcomes : this.selectedStepContainerKind() === 'none');
  });

  readonly selectedStepSupportsOnError = computed(() => {
    const step = this.selectedStep();
    if (!step) return false;
    const meta = this.selectedStepMeta();
    return !!step.onError || (meta ? meta.capabilities.supportsOnError : this.selectedStepContainerKind() === 'none');
  });

  readonly missingEnumOutcomes = computed(() => {
    const step = this.selectedStep();
    const meta = this.selectedStepMeta();
    if (!step?.outcomes || !meta?.outputEnumFields?.length) return [];
    const enumField = meta.outputEnumFields[0];
    return enumField.values.filter((v) => !(v in step.outcomes!));
  });

  readonly otherStepIds = computed(() => {
    const cur = this.selectedStep()?.id;
    return this.definition().steps.filter((s) => s.id !== cur).map((s) => s.id);
  });

  readonly selectedStepIsBranch = computed(() => {
    const s = this.selectedStep();
    return !!s?.outcomes && Object.keys(s.outcomes).length > 0;
  });

  readonly selectedOutcomeEntries = computed(() => {
    const outcomes = this.selectedStep()?.outcomes ?? {};
    return Object.entries(outcomes).map(([key, target]) => ({ key, target }));
  });

  readonly tagsText = computed(() => (this.definition().metadata.tags ?? []).join(', '));

  readonly inputSchemaText = computed(() => {
    const s = this.definition().metadata.inputSchema;
    return s ? JSON.stringify(s, null, 2) : '';
  });

  readonly outputSchemaText = computed(() => {
    const s = this.definition().metadata.outputSchema;
    return s ? JSON.stringify(s, null, 2) : '';
  });

  readonly diagnostics = computed(() =>
    validateWorkflow(this.definition(), this.rawText(), {
      knownSteps: this.discoverySteps(),
      supportedLanguages: this.supportedLanguages(),
    }),
  );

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

    effect(() => {
      const focusId = this.studio.focusWorkflowId();
      if (focusId) {
        this.studio.focusWorkflowId.set(null);
        const found = this.catalog().find((c) => c.id === focusId);
        if (found) void this.openWorkflow(found.id, found.version);
      }
    });
  }

  toggleRail(): void {
    this.railCollapsed.update((v) => !v);
  }

  private refreshLocalDrafts(): void {
    this.localDrafts.set(listLocalDrafts('workflow', this.studio.draftNamespace()));
  }

  private persistCurrentDraft(formatted: string, def: WorkflowDefinitionModel): void {
    const id = this.selectedId().trim();
    if (!id) return;
    const ns = this.studio.draftNamespace();
    if (this.isNewDraft() || simpleContentHash(formatted) !== this.publishedHash()) {
      const updated = saveLocalDraft('workflow', ns, {
        id,
        isNew: this.isNewDraft(),
        baseVersion: this.isNewDraft() ? null : this.currentVersion(),
        displayName: def.metadata?.displayName?.trim() || id,
        text: formatted,
      });
      this.localDrafts.set(updated);
    } else {
      this.localDrafts.set(removeLocalDraft('workflow', ns, id));
    }
  }

  async loadCatalog(): Promise<void> {
    try {
      this.refreshLocalDrafts();
      const list = await this.studio.backend().listDefinitions({ type: 'workflow' });
      this.catalog.set(list);
      const focusId = this.studio.focusWorkflowId();
      const curId = this.selectedId();
      const hasCurrentDraft = curId && this.localDrafts().some((d) => d.id === curId);
      if (this.isNewDraft() && hasCurrentDraft && !focusId) {
        return;
      }
      const target = (focusId ? list.find((x) => x.id === focusId) : null) ?? list[0];
      if (target && (!curId || !list.some((x) => x.id === curId) || focusId)) {
        this.studio.focusWorkflowId.set(null);
        await this.openWorkflow(target.id, target.version);
      } else if (list.length === 0 && this.localDrafts().length > 0 && !curId) {
        this.openLocalDraft(this.localDrafts()[0].id);
      }
    } catch (err) {
      this.studio.notify('error', 'Failed to load workflows', err instanceof Error ? err.message : String(err));
    }
  }

  async openWorkflow(id: string, version: number): Promise<void> {
    try {
      const detail = await this.studio.backend().getDefinitionVersion(id, version);
      const publishedParsed = JSON.parse(detail.text) as WorkflowDefinitionModel;
      const publishedFormatted = JSON.stringify(publishedParsed, null, 2);

      const savedDraft = getLocalDraft('workflow', this.studio.draftNamespace(), detail.id);
      let activeDef = publishedParsed;
      let activeFormatted = publishedFormatted;
      if (savedDraft && !savedDraft.isNew) {
        try {
          activeDef = JSON.parse(savedDraft.text) as WorkflowDefinitionModel;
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
      this.schemaEditError.set(null);
      this.layout.set(layoutWorkflowGraph(activeDef, {}, true));
      this.selectedStepId.set(activeDef.steps[0]?.id ?? null);
      this.undoStack.set([]);
      this.redoStack.set([]);
    } catch (err) {
      this.studio.notify('error', `Failed to open ${id}`, err instanceof Error ? err.message : String(err));
    }
  }

  openLocalDraft(id: string): void {
    const draft = getLocalDraft('workflow', this.studio.draftNamespace(), id);
    if (!draft) return;
    if (!draft.isNew && draft.baseVersion !== null) {
      void this.openWorkflow(draft.id, draft.baseVersion);
      return;
    }
    try {
      const parsed = JSON.parse(draft.text) as WorkflowDefinitionModel;
      const formatted = JSON.stringify(parsed, null, 2);
      this.selectedId.set(draft.id);
      this.currentVersion.set(1);
      this.isNewDraft.set(true);
      this.publishedSnapshot.set('{}');
      this.publishedHash.set('');
      this.definition.set(parsed);
      this.rawText.set(formatted);
      this.rawParseError.set(null);
      this.schemaEditError.set(null);
      this.layout.set(layoutWorkflowGraph(parsed, {}, true));
      this.selectedStepId.set(parsed.steps[0]?.id ?? null);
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
    const def: WorkflowDefinitionModel = { ...seeded.definition, id: candidateId };
    const formatted = JSON.stringify(def, null, 2);
    this.selectedId.set(candidateId);
    this.currentVersion.set(1);
    this.isNewDraft.set(true);
    this.publishedSnapshot.set('{}');
    this.publishedHash.set('');
    this.definition.set(def);
    this.rawText.set(formatted);
    this.rawParseError.set(null);
    this.schemaEditError.set(null);
    this.layout.set(layoutWorkflowGraph(def, {}, true));
    this.selectedStepId.set(def.steps[0]?.id ?? null);
    this.undoStack.set([]);
    this.redoStack.set([]);
    this.viewMode.set('guided');
    this.guidedStep.set(0);
    this.mobileGuidedPane.set('form');
    this.persistCurrentDraft(formatted, def);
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
      this.localDrafts.set(renameLocalDraft('workflow', this.studio.draftNamespace(), oldId, nextId));
      this.selectedId.set(nextId);
    }
    const def: WorkflowDefinitionModel = { ...seeded.definition, id: this.selectedId() || nextId };
    this.undoStack.update((stack) => [...stack.slice(-(MAX_HISTORY - 1)), structuredClone(this.definition())]);
    this.redoStack.set([]);
    this.applyDefinition(def, layoutWorkflowGraph(def, {}, true));
    this.selectedStepId.set(def.steps[0]?.id ?? null);
    this.studio.notify('info', `Loaded "${chosen.name}" blueprint into draft.`);
  }

  updateDraftId(rawId: string): void {
    if (!this.isNewDraft()) return;
    const nextId = slugifyIdentifier(rawId, '');
    const oldId = this.selectedId();
    if (!nextId || nextId === oldId) return;
    this.localDrafts.set(renameLocalDraft('workflow', this.studio.draftNamespace(), oldId, nextId));
    this.selectedId.set(nextId);
    const updated = { ...structuredClone(this.definition()), id: nextId };
    this.applyDefinition(updated);
  }

  onGuidedDefinitionChange(next: WorkflowDefinitionModel): void {
    const prev = structuredClone(this.definition());
    this.undoStack.update((stack) => [...stack.slice(-(MAX_HISTORY - 1)), prev]);
    this.redoStack.set([]);
    this.applyDefinition(next);
    if (!findStepContext(next.steps ?? [], this.selectedStepId())) {
      this.selectedStepId.set(next.steps[0]?.id ?? null);
    }
  }

  async discardLocalDraft(id: string): Promise<void> {
    const ns = this.studio.draftNamespace();
    const draft = getLocalDraft('workflow', ns, id);
    this.localDrafts.set(removeLocalDraft('workflow', ns, id));
    if (this.selectedId() === id) {
      if (draft && !draft.isNew && draft.baseVersion !== null) {
        await this.openWorkflow(id, draft.baseVersion);
      } else if (this.catalog().length > 0) {
        await this.openWorkflow(this.catalog()[0].id, this.catalog()[0].version);
      } else if (this.localDrafts().length > 0) {
        this.openLocalDraft(this.localDrafts()[0].id);
      }
    }
    this.studio.notify('info', `Discarded local draft "${id}".`);
  }

  private applyDefinition(next: WorkflowDefinitionModel, layoutOverride?: LayoutMap): void {
    const formatted = JSON.stringify(next, null, 2);
    this.definition.set(next);
    this.rawText.set(formatted);
    this.rawParseError.set(null);
    this.layout.set(layoutWorkflowGraph(next, layoutOverride ?? this.layout(), false));
    this.persistCurrentDraft(formatted, next);
  }

  private mutate(fn: (draft: WorkflowDefinitionModel) => void, layoutOverride?: LayoutMap): void {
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
    if (!findStepContext(prev.steps ?? [], this.selectedStepId())) {
      this.selectedStepId.set(prev.steps[0]?.id ?? null);
    }
  }

  redo(): void {
    const stack = this.redoStack();
    if (stack.length === 0) return;
    const next = stack[stack.length - 1];
    this.redoStack.set(stack.slice(0, -1));
    this.undoStack.update((u) => [...u.slice(-(MAX_HISTORY - 1)), structuredClone(this.definition())]);
    this.applyDefinition(next);
    if (!findStepContext(next.steps ?? [], this.selectedStepId())) {
      this.selectedStepId.set(next.steps[0]?.id ?? null);
    }
  }

  onRawChange(text: string): void {
    this.rawText.set(text);
    try {
      const parsed = JSON.parse(text) as WorkflowDefinitionModel;
      if (!parsed || !Array.isArray(parsed.steps)) throw new Error('Missing "steps" array.');
      this.definition.set(parsed);
      this.rawParseError.set(null);
      this.layout.set(layoutWorkflowGraph(parsed, this.layout(), false));
      this.persistCurrentDraft(text, parsed);
    } catch (err) {
      this.rawParseError.set(err instanceof Error ? err.message : 'Invalid JSON');
    }
  }

  onSelectStep(stepId: string): void {
    this.selectedStepId.set(stepId);
    this.inspectorTab.set('step');
  }

  selectParentStep(): void {
    const parentId = this.selectedStepContext()?.parentStep?.id;
    if (parentId) this.selectedStepId.set(parentId);
  }

  onStepConnected(ev: WorkflowEdgeRef): void {
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === ev.sourceId);
      if (!step) return;
      if (ev.outcomeKey === null) {
        delete step.outcomes;
        delete step.outcomeFrom;
        delete step.default;
        step.next = ev.targetId;
      } else if (ev.outcomeKey === '__default__') {
        step.default = ev.targetId;
      } else {
        step.outcomes ??= {};
        step.outcomes[ev.outcomeKey] = ev.targetId;
      }
    });
    this.studio.notify('success', 'Wired step edge', `${ev.sourceId} → ${ev.targetId}`);
  }

  onEdgeDeleted(ev: WorkflowEdgeRef): void {
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === ev.sourceId);
      if (!step) return;
      if (ev.outcomeKey === null) {
        if (step.next === ev.targetId) delete step.next;
      } else if (ev.outcomeKey === '__default__') {
        if (step.default === ev.targetId) delete step.default;
      } else if (step.outcomes && step.outcomes[ev.outcomeKey] === ev.targetId) {
        delete step.outcomes[ev.outcomeKey];
        if (Object.keys(step.outcomes).length === 0) {
          delete step.outcomes;
          delete step.outcomeFrom;
          delete step.default;
        }
      }
    });
    this.studio.notify('info', 'Disconnected step edge', `${ev.sourceId} ↛ ${ev.targetId}`);
  }

  onEdgeReassigned(ev: WorkflowEdgeReassignEvent): void {
    if (!ev.nextSourceId || !ev.nextTargetId) {
      this.onEdgeDeleted({
        sourceId: ev.previousSourceId,
        outcomeKey: ev.previousOutcomeKey,
        targetId: ev.previousTargetId,
      });
      return;
    }
    const nextSourceId = ev.nextSourceId;
    const nextTargetId = ev.nextTargetId;
    if (nextSourceId === nextTargetId) return;

    this.mutate((d) => {
      const prevStep = d.steps.find((s) => s.id === ev.previousSourceId);
      const nextStep = d.steps.find((s) => s.id === nextSourceId);
      if (!prevStep || !nextStep) return;

      // Clear previous edge
      if (ev.previousOutcomeKey === null) {
        if (prevStep.next === ev.previousTargetId) delete prevStep.next;
      } else if (ev.previousOutcomeKey === '__default__') {
        if (prevStep.default === ev.previousTargetId) delete prevStep.default;
      } else if (prevStep.outcomes && prevStep.outcomes[ev.previousOutcomeKey] === ev.previousTargetId) {
        delete prevStep.outcomes[ev.previousOutcomeKey];
      }

      // Wire new edge
      if (ev.nextOutcomeKey === null) {
        delete nextStep.outcomes;
        delete nextStep.outcomeFrom;
        delete nextStep.default;
        nextStep.next = nextTargetId;
      } else if (ev.nextOutcomeKey === '__default__') {
        nextStep.default = nextTargetId;
      } else {
        nextStep.outcomes ??= {};
        nextStep.outcomes[ev.nextOutcomeKey] = nextTargetId;
      }
    });
    this.studio.notify('success', 'Reassigned step edge', `${nextSourceId} → ${nextTargetId}`);
  }

  private createStepTemplate(logicalName: string, stepId: string, allowOutputPath = true): StepDefinitionModel {
    const meta = this.discoverySteps().find((d) => d.logicalName.toLowerCase() === logicalName.toLowerCase());
    const step: StepDefinitionModel = { id: stepId, stepType: logicalName };
    const lower = logicalName.toLowerCase();

    if (lower === 'foreach') {
      step.foreach = '$.items';
      step.runParallel = false;
      step.do = [{ id: `${stepId}-item`, stepType: 'send-notification', inputPath: '$' }];
    } else if (lower === 'if') {
      step.if = '$.flag';
      step.do = [{ id: `${stepId}-then`, stepType: 'send-notification', inputPath: '$' }];
    } else if (lower === 'while') {
      step.while = '$.keepGoing';
      step.do = [{ id: `${stepId}-iter`, stepType: 'http-call', inputPath: '$.req', outputPath: '$.res' }];
    } else if (lower === 'parallel') {
      step.branches = [[{ id: `${stepId}-b1`, stepType: 'send-notification', inputPath: '$' }]];
    } else if (lower === 'delay') {
      step.delay = '00:05:00';
    } else if (lower === 'schedule') {
      step.schedule = '00:10:00';
      step.do = [{ id: `${stepId}-sched`, stepType: 'send-notification', inputPath: '$' }];
    } else if (lower === 'recur') {
      step.recur = { every: '00:01:00', until: '$.done' };
      step.do = [{ id: `${stepId}-tick`, stepType: 'send-notification', inputPath: '$' }];
    } else if (lower === 'waitfor') {
      step.waitFor = { event: 'external.ack', key: '$.id' };
      if (allowOutputPath) step.outputPath = '$.ack';
    } else if (lower === 'publishevent') {
      step.publishEvent = { event: 'external.ready', key: '$.id' };
    } else {
      const supportsIn = meta ? meta.capabilities.supportsInputPath : true;
      const supportsOut = meta ? meta.capabilities.supportsOutputPath : true;
      if (supportsIn) step.inputPath = '$';
      if (allowOutputPath && supportsOut) step.outputPath = '$.result';
    }
    if (meta?.capabilities.supportsOnError) {
      step.onError = { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'suspend' };
    }
    return step;
  }

  appendStep(logicalName: string): void {
    const stepId = makeUniqueStepId(this.definition().steps, logicalName);
    const step = this.createStepTemplate(logicalName, stepId, true);

    this.mutate((d) => {
      const prev = d.steps[d.steps.length - 1];
      if (prev && !prev.next && !(prev.outcomes && Object.keys(prev.outcomes).length)) {
        prev.next = stepId;
      }
      d.steps.push(step);
    });
    this.selectedStepId.set(stepId);
    this.inspectorTab.set('step');
  }

  onAddChildStep(ev: WorkflowAddChildEvent): void {
    const defaultLeaf = this.leafDiscoverySteps()[0]?.logicalName ?? 'send-notification';
    const childId = makeUniqueStepId(this.definition().steps, `${ev.parentId}-step`);
    const parent = this.definition().steps.find((s) => s.id === ev.parentId);
    if (!parent) return;
    const allowWriteBack = WRITEBACK_CONTAINERS.has(parent.stepType.toLowerCase());
    const child = this.createStepTemplate(defaultLeaf, childId, allowWriteBack);
    delete child.onError;

    this.mutate((d) => {
      const target = d.steps.find((s) => s.id === ev.parentId);
      if (!target) return;
      if (target.stepType.toLowerCase() === 'parallel' || Array.isArray(target.branches)) {
        target.branches ??= [[]];
        const bIdx = ev.branchIndex ?? 0;
        while (target.branches.length <= bIdx) target.branches.push([]);
        target.branches[bIdx].push(child);
      } else {
        target.do ??= [];
        target.do.push(child);
      }
    });
    this.selectedStepId.set(childId);
    this.inspectorTab.set('step');
  }

  addBodyStep(): void {
    const step = this.selectedStep();
    if (!step) return;
    this.onAddChildStep({ parentId: step.id });
  }

  addParallelBranch(): void {
    const step = this.selectedStep();
    if (!step) return;
    const defaultLeaf = this.leafDiscoverySteps()[0]?.logicalName ?? 'send-notification';
    const childId = makeUniqueStepId(this.definition().steps, `${step.id}-b`);
    const child = this.createStepTemplate(defaultLeaf, childId, false);
    delete child.onError;

    this.mutate((d) => {
      const target = d.steps.find((s) => s.id === step.id);
      if (!target) return;
      target.branches ??= [];
      target.branches.push([child]);
    });
  }

  removeParallelBranch(branchIdx: number): void {
    const step = this.selectedStep();
    if (!step?.branches || step.branches.length <= 1) return;
    this.mutate((d) => {
      const target = d.steps.find((s) => s.id === step.id);
      if (!target?.branches || target.branches.length <= 1) return;
      target.branches.splice(branchIdx, 1);
    });
  }

  addBranchStep(branchIdx: number): void {
    const step = this.selectedStep();
    if (!step) return;
    this.onAddChildStep({ parentId: step.id, branchIndex: branchIdx });
  }

  deleteStepById(id: string): void {
    const ctx = findStepContext(this.definition().steps, id);
    if (!ctx || ctx.step.id !== id) return;

    if (ctx.location === 'top') {
      if (this.definition().steps.length <= 1) return;
      this.mutate((d) => {
        d.steps = d.steps.filter((s) => s.id !== id);
        for (const s of d.steps) {
          if (s.next === id) delete s.next;
          if (s.default === id) delete s.default;
          if (s.onError?.compensateWith === id) delete s.onError.compensateWith;
          if (s.outcomes) {
            for (const [k, v] of Object.entries(s.outcomes)) {
              if (v === id) delete s.outcomes[k];
            }
          }
        }
      });
      if (this.selectedStepId() === id) {
        this.selectedStepId.set(this.definition().steps[0]?.id ?? null);
      }
      return;
    }

    const parentId = ctx.parentStep!.id;
    this.mutate((d) => {
      const parent = d.steps.find((s) => s.id === parentId);
      if (!parent) return;
      if (ctx.location === 'do' && parent.do) {
        parent.do = parent.do.filter((c) => c.id !== id);
      } else if (ctx.location === 'branch' && parent.branches && ctx.branchIndex !== null) {
        const branch = parent.branches[ctx.branchIndex];
        if (branch) {
          parent.branches[ctx.branchIndex] = branch.filter((c) => c.id !== id);
        }
      }
    });
    if (this.selectedStepId() === id) {
      this.selectedStepId.set(parentId);
    }
  }

  deleteSelectedStep(): void {
    const id = this.selectedStep()?.id;
    if (id) this.deleteStepById(id);
  }

  renameSelectedStep(rawNewId: string): void {
    const oldId = this.selectedStep()?.id;
    const newId = rawNewId.trim();
    if (!oldId || !newId || oldId === newId) return;
    if (collectAllStepIds(this.definition().steps).has(newId)) {
      this.studio.notify('warning', 'Duplicate step ID', `"${newId}" is already used in this workflow.`);
      return;
    }

    const updatedLayout: LayoutMap = { ...this.layout() };
    if (updatedLayout[oldId]) {
      updatedLayout[newId] = { ...updatedLayout[oldId] };
      delete updatedLayout[oldId];
    }

    this.mutate((d) => {
      const target = locateMutableStep(d.steps, oldId);
      if (!target) return;
      target.id = newId;
      for (const s of d.steps) {
        if (s.next === oldId) s.next = newId;
        if (s.default === oldId) s.default = newId;
        if (s.onError?.compensateWith === oldId) s.onError.compensateWith = newId;
        if (s.outcomes) {
          for (const [k, v] of Object.entries(s.outcomes)) {
            if (v === oldId) s.outcomes[k] = newId;
          }
        }
      }
    }, updatedLayout);

    this.selectedStepId.set(newId);
  }

  changeSelectedStepType(stepType: string): void {
    const ctx = this.selectedStepContext();
    if (!ctx || !stepType || ctx.step.stepType === stepType) return;
    const lower = stepType.toLowerCase();
    const id = ctx.step.id;

    this.mutate((d) => {
      const target = locateMutableStep(d.steps, id);
      if (!target) return;
      target.stepType = stepType;
      // Clear shape-specific fields that belong to other built-in shapes
      if (lower !== 'foreach') {
        delete target.foreach;
        delete target.runParallel;
      }
      if (lower !== 'if') delete target.if;
      if (lower !== 'while') delete target.while;
      if (lower !== 'delay') delete target.delay;
      if (lower !== 'schedule') delete target.schedule;
      if (lower !== 'recur') delete target.recur;
      if (lower !== 'waitfor') delete target.waitFor;
      if (lower !== 'publishevent') delete target.publishEvent;
      if (lower !== 'parallel') delete target.branches;
      if (!DO_CONTAINER_TYPES.has(lower)) delete target.do;

      // Initialize shape-specific defaults when switching to a built-in shape
      if (lower === 'foreach') {
        target.foreach ??= '$.items';
        target.do ??= [{ id: makeUniqueStepId(d.steps, `${id}-item`), stepType: 'send-notification', inputPath: '$' }];
      } else if (lower === 'if') {
        target.if ??= '$.flag';
        target.do ??= [{ id: makeUniqueStepId(d.steps, `${id}-then`), stepType: 'send-notification', inputPath: '$' }];
      } else if (lower === 'while') {
        target.while ??= '$.keepGoing';
        target.do ??= [{ id: makeUniqueStepId(d.steps, `${id}-iter`), stepType: 'http-call', inputPath: '$' }];
      } else if (lower === 'parallel') {
        target.branches ??= [[{ id: makeUniqueStepId(d.steps, `${id}-b1`), stepType: 'send-notification', inputPath: '$' }]];
      } else if (lower === 'delay') {
        target.delay ??= '00:05:00';
      } else if (lower === 'schedule') {
        target.schedule ??= '00:10:00';
        target.do ??= [{ id: makeUniqueStepId(d.steps, `${id}-sched`), stepType: 'send-notification', inputPath: '$' }];
      } else if (lower === 'recur') {
        target.recur ??= { every: '00:01:00', until: '$.done' };
        target.do ??= [{ id: makeUniqueStepId(d.steps, `${id}-tick`), stepType: 'send-notification', inputPath: '$' }];
      } else if (lower === 'waitfor') {
        target.waitFor ??= { event: 'external.ack', key: '$.id' };
      } else if (lower === 'publishevent') {
        target.publishEvent ??= { event: 'external.ready', key: '$.id' };
      }

      const nextMeta = this.discoverySteps().find((s) => s.logicalName.toLowerCase() === lower);
      if (NO_INPUT_PATH_TYPES.has(lower) || (nextMeta && !nextMeta.capabilities.supportsInputPath)) {
        delete target.inputPath;
      }
      if (NO_OUTPUT_PATH_TYPES.has(lower) || (nextMeta && !nextMeta.capabilities.supportsOutputPath)) {
        delete target.outputPath;
      }
      if (DO_CONTAINER_TYPES.has(lower) || lower === 'parallel' || (nextMeta && !nextMeta.capabilities.supportsOutcomes)) {
        delete target.outcomes;
        delete target.outcomeFrom;
        delete target.default;
      }
      if (DO_CONTAINER_TYPES.has(lower) || lower === 'parallel' || (nextMeta && !nextMeta.capabilities.supportsOnError)) {
        delete target.onError;
      }
    });
  }

  moveSelectedStep(delta: -1 | 1): void {
    const ctx = this.selectedStepContext();
    if (!ctx) return;
    const targetIdx = ctx.index + delta;
    if (targetIdx < 0 || targetIdx >= ctx.siblingCount) return;

    this.mutate((d) => {
      if (ctx.location === 'top') {
        const [item] = d.steps.splice(ctx.index, 1);
        d.steps.splice(targetIdx, 0, item);
      } else if (ctx.location === 'do') {
        const parent = d.steps.find((s) => s.id === ctx.parentStep!.id);
        if (!parent?.do) return;
        const [item] = parent.do.splice(ctx.index, 1);
        parent.do.splice(targetIdx, 0, item);
      } else if (ctx.location === 'branch' && ctx.branchIndex !== null) {
        const parent = d.steps.find((s) => s.id === ctx.parentStep!.id);
        const branch = parent?.branches?.[ctx.branchIndex];
        if (!branch) return;
        const [item] = branch.splice(ctx.index, 1);
        branch.splice(targetIdx, 0, item);
      }
    });
  }

  setSelectedStepAsEntry(): void {
    const ctx = this.selectedStepContext();
    if (!ctx || ctx.location !== 'top' || ctx.index === 0) return;
    this.mutate((d) => {
      const [item] = d.steps.splice(ctx.index, 1);
      d.steps.unshift(item);
    });
  }

  updateStepField(
    field: 'inputPath' | 'outputPath' | 'next' | 'outcomeFrom' | 'default' | 'foreach' | 'if' | 'while' | 'delay' | 'schedule',
    val: string,
  ): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step) return;
      const clean = val.trim();
      if (!clean || clean === '__none__') delete step[field];
      else step[field] = clean;
    });
  }

  toggleRunParallel(checked: boolean): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step) return;
      step.runParallel = checked;
    });
  }

  updateRecurField(field: 'every' | 'until', val: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step) return;
      step.recur ??= {};
      const clean = val.trim();
      if (clean) step.recur[field] = clean;
      else delete step.recur[field];
    });
  }

  updateWaitForField(field: 'event' | 'key', val: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step) return;
      step.waitFor ??= { event: '', key: '' };
      step.waitFor[field] = val.trim();
    });
  }

  updatePublishEventField(field: 'event' | 'key' | 'payload', val: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step) return;
      step.publishEvent ??= { event: '', key: '' };
      const clean = val.trim();
      if (field === 'payload') {
        if (clean) step.publishEvent.payload = clean;
        else delete step.publishEvent.payload;
      } else {
        step.publishEvent[field] = clean;
      }
    });
  }

  setRoutingMode(mode: 'linear' | 'branch'): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    const meta = this.selectedStepMeta();
    const fallback = this.otherStepIds()[0] ?? '';
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step) return;
      if (mode === 'linear') {
        delete step.outcomes;
        delete step.outcomeFrom;
        delete step.default;
        if (fallback) step.next = fallback;
      } else {
        delete step.next;
        if (meta?.outputEnumFields?.length) {
          step.outcomeFrom = meta.defaultOutcomePath || meta.outputEnumFields[0].path;
          step.outcomes = {};
          for (const v of meta.outputEnumFields[0].values) {
            if (fallback) step.outcomes[v] = fallback;
          }
        } else {
          step.outcomeFrom = meta?.defaultOutcomePath || '$.result';
          step.outcomes = fallback ? { ok: fallback } : {};
        }
      }
    });
  }

  addOutcomeEntry(): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    const fallback = this.otherStepIds()[0] ?? '';
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step) return;
      step.outcomes ??= {};
      let n = Object.keys(step.outcomes).length + 1;
      let key = `outcome_${n}`;
      while (key in step.outcomes) {
        n++;
        key = `outcome_${n}`;
      }
      step.outcomes[key] = fallback;
    });
  }

  renameOutcomeKey(oldKey: string, rawNewKey: string): void {
    const id = this.selectedStep()?.id;
    const newKey = rawNewKey.trim();
    if (!id || !newKey || oldKey === newKey) return;
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step?.outcomes || !(oldKey in step.outcomes)) return;
      const rebuilt: Record<string, string> = {};
      for (const [k, v] of Object.entries(step.outcomes)) {
        rebuilt[k === oldKey ? newKey : k] = v;
      }
      step.outcomes = rebuilt;
    });
  }

  updateOutcomeTarget(key: string, target: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (step?.outcomes) step.outcomes[key] = target;
    });
  }

  removeOutcomeEntry(key: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step?.outcomes) return;
      delete step.outcomes[key];
      if (Object.keys(step.outcomes).length === 0) {
        delete step.outcomes;
        delete step.outcomeFrom;
        delete step.default;
      }
    });
  }

  fillMissingEnumOutcomes(): void {
    const id = this.selectedStep()?.id;
    const missing = this.missingEnumOutcomes();
    const fallback = this.otherStepIds()[0] ?? '';
    if (!id || missing.length === 0) return;
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step) return;
      step.outcomes ??= {};
      for (const key of missing) {
        step.outcomes[key] = fallback;
      }
    });
  }

  toggleOnError(enabled: boolean): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step) return;
      if (enabled) step.onError = { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'suspend' };
      else delete step.onError;
    });
  }

  updateOnErrorBehavior(behavior: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    const fallback = this.otherStepIds()[0] ?? '';
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step?.onError) return;
      step.onError.behavior = behavior;
      if (behavior === 'retry') {
        step.onError.retryInterval ??= '00:00:30';
        step.onError.maxRetries ??= 2;
        step.onError.onExhausted ??= 'suspend';
        if (step.onError.onExhausted !== 'compensate') delete step.onError.compensateWith;
      } else if (behavior === 'compensate') {
        delete step.onError.retryInterval;
        delete step.onError.maxRetries;
        delete step.onError.onExhausted;
        if (!step.onError.compensateWith && fallback) step.onError.compensateWith = fallback;
      } else {
        delete step.onError.retryInterval;
        delete step.onError.maxRetries;
        delete step.onError.onExhausted;
        delete step.onError.compensateWith;
      }
    });
  }

  updateOnErrorField(field: 'retryInterval' | 'compensateWith' | 'onExhausted', val: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step?.onError) return;
      const clean = val.trim();
      if (!clean || clean === '__none__') delete step.onError[field];
      else step.onError[field] = clean;
      if (field === 'onExhausted' && clean !== 'compensate' && step.onError.behavior !== 'compensate') {
        delete step.onError.compensateWith;
      }
    });
  }

  updateOnErrorMaxRetries(val: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    const parsed = Number.parseInt(val, 10);
    this.mutate((d) => {
      const step = locateMutableStep(d.steps, id);
      if (!step?.onError) return;
      if (Number.isFinite(parsed) && parsed >= 0) step.onError.maxRetries = parsed;
      else delete step.onError.maxRetries;
    });
  }

  updateWorkflowId(val: string): void {
    const clean = val.trim();
    if (!clean) return;
    this.mutate((d) => {
      d.id = clean;
    });
  }

  updateWorkflowVersion(val: string): void {
    const parsed = Number.parseInt(val, 10);
    if (!Number.isFinite(parsed) || parsed < 1) return;
    this.mutate((d) => {
      d.version = parsed;
    });
  }

  updateMetadata(field: 'displayName' | 'description' | 'category', val: string): void {
    this.mutate((d) => {
      d.metadata[field] = val;
    });
  }

  updateTags(csv: string): void {
    const tags = csv
      .split(',')
      .map((t) => t.trim())
      .filter(Boolean);
    this.mutate((d) => {
      if (tags.length > 0) d.metadata.tags = tags;
      else delete d.metadata.tags;
    });
  }

  setInputLanguage(lang: string): void {
    this.mutate((d) => {
      d.inputLanguage = lang;
    });
  }

  addEmittedEvent(): void {
    this.mutate((d) => {
      d.metadata.emittedEvents ??= [];
      d.metadata.emittedEvents.push({
        event: `workflow.event_${d.metadata.emittedEvents.length + 1}`,
        description: 'Emitted upon completion.',
      });
    });
  }

  updateEmittedEvent(idx: number, field: 'event' | 'description', val: string): void {
    this.mutate((d) => {
      const item = d.metadata.emittedEvents?.[idx];
      if (!item) return;
      const clean = val.trim();
      if (field === 'event') {
        if (clean) item.event = clean;
      } else {
        if (clean) item.description = clean;
        else delete item.description;
      }
    });
  }

  removeEmittedEvent(idx: number): void {
    this.mutate((d) => {
      d.metadata.emittedEvents?.splice(idx, 1);
    });
  }

  updateWorkflowSchema(field: 'inputSchema' | 'outputSchema', raw: string): void {
    const trimmed = raw.trim();
    if (!trimmed) {
      this.schemaEditError.set(null);
      this.mutate((d) => {
        delete d.metadata[field];
      });
      return;
    }
    try {
      const parsed: unknown = JSON.parse(trimmed);
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
        this.schemaEditError.set(`${field} must be a JSON object.`);
        return;
      }
      this.schemaEditError.set(null);
      this.mutate((d) => {
        d.metadata[field] = parsed as Record<string, unknown>;
      });
    } catch (err) {
      this.schemaEditError.set(err instanceof Error ? err.message : `Invalid ${field} JSON.`);
    }
  }

  autoLayout(): void {
    this.layout.set(layoutWorkflowGraph(this.definition(), {}, true));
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
        kind: 'Workflow',
        text: this.rawText(),
      });
      this.currentVersion.set(res.definition.version);
      this.isNewDraft.set(false);
      this.publishedSnapshot.set(this.rawText());
      this.publishedHash.set(simpleContentHash(this.rawText()));
      this.localDrafts.set(removeLocalDraft('workflow', this.studio.draftNamespace(), id));
      this.studio.hostCallbacks?.onDefinitionPublished?.(res.definition.id, res.definition.version, 'Workflow');
      await this.studio.refreshDiscovery();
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

  async runWorkflow(): Promise<void> {
    const backend = this.studio.backend();
    if (!backend.launchDemoRun) {
      this.studio.notify('info', 'Standalone launch endpoint pending', 'See design §5 (POST /v1/workflows/{id}/runs).');
      return;
    }
    const run = await backend.launchDemoRun(this.selectedId());
    this.studio.focusRunId.set(run.instanceId);
    this.studio.hostCallbacks?.onRunLaunched?.(this.selectedId(), run.instanceId);
    this.studio.notify('success', `Launched ${this.selectedId()}`, `Instance ${run.instanceId} is Runnable.`);
    const target = this.studio.basePath ? `${this.studio.basePath}/runs` : '/runs';
    if (this.studio.hostCallbacks?.navigate) this.studio.hostCallbacks.navigate(target);
    else void this.router.navigate([target]);
  }
}
