import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  type CreateWorkflowModel,
  type DefinitionSummaryModel,
  type EditorViewMode,
  type LayoutMap,
  type StepDefinitionModel,
  StudioService,
  type WorkflowDefinitionModel,
  layoutWorkflowGraph,
  simpleContentHash,
  validateWorkflow,
} from '../core';
import { PreferencesService } from '../preferences/preferences.service';

@Injectable()
export class WorkflowsViewModel {
  private readonly studio = inject(StudioService);
  private readonly prefs = inject(PreferencesService);
  private readonly router = inject(Router);

  readonly isDark = computed(() => this.prefs.isDark());
  readonly canPublish = computed(() => this.studio.hasScope('definitions:publish'));
  readonly discoverySteps = computed(() => this.studio.discoverySteps());
  readonly supportedLanguages = computed(() => this.studio.capabilities().expressionLanguages.supported);

  readonly catalog = signal<DefinitionSummaryModel[]>([]);
  readonly leftTab = signal<'palette' | 'catalog'>('palette');
  readonly paletteQuery = signal('');

  readonly selectedId = signal('');
  readonly currentVersion = signal(1);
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
  readonly viewMode = signal<EditorViewMode>('split');
  readonly inspectorTab = signal<'step' | 'metadata'>('step');

  readonly rawText = signal('{}');
  readonly rawParseError = signal<string | null>(null);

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

  readonly selectedStep = computed<StepDefinitionModel | null>(() => {
    const id = this.selectedStepId();
    return this.definition().steps.find((s) => s.id === id) ?? this.definition().steps[0] ?? null;
  });

  readonly selectedStepMeta = computed(() => {
    const step = this.selectedStep();
    if (!step) return null;
    return this.discoverySteps().find((d) => d.logicalName.toLowerCase() === step.stepType.toLowerCase()) ?? null;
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

  readonly diagnostics = computed(() =>
    validateWorkflow(this.definition(), this.rawText(), {
      knownSteps: this.discoverySteps(),
      supportedLanguages: this.supportedLanguages(),
    }),
  );

  readonly errorCount = computed(() => this.diagnostics().filter((d) => d.severity === 'error').length);
  readonly warningCount = computed(() => this.diagnostics().filter((d) => d.severity === 'warning').length);
  readonly isDirty = computed(() => simpleContentHash(this.rawText()) !== this.publishedHash());

  constructor() {
    effect(() => {
      const _backend = this.studio.backend();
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

  async loadCatalog(): Promise<void> {
    try {
      const list = await this.studio.backend().listDefinitions({ type: 'workflow' });
      this.catalog.set(list);
      const focusId = this.studio.focusWorkflowId();
      const target = (focusId ? list.find((x) => x.id === focusId) : null) ?? list[0];
      if (target && (!this.selectedId() || !list.some((x) => x.id === this.selectedId()) || focusId)) {
        this.studio.focusWorkflowId.set(null);
        await this.openWorkflow(target.id, target.version);
      }
    } catch (err) {
      this.studio.notify('error', 'Failed to load workflows', err instanceof Error ? err.message : String(err));
    }
  }

  async openWorkflow(id: string, version: number): Promise<void> {
    try {
      const detail = await this.studio.backend().getDefinitionVersion(id, version);
      const parsed = JSON.parse(detail.text) as WorkflowDefinitionModel;
      const formatted = JSON.stringify(parsed, null, 2);
      this.selectedId.set(detail.id);
      this.currentVersion.set(detail.version);
      this.publishedSnapshot.set(formatted);
      this.publishedHash.set(simpleContentHash(formatted));
      this.definition.set(parsed);
      this.rawText.set(formatted);
      this.rawParseError.set(null);
      this.layout.set(layoutWorkflowGraph(parsed, {}, true));
      this.selectedStepId.set(parsed.steps[0]?.id ?? null);
    } catch (err) {
      this.studio.notify('error', `Failed to open ${id}`, err instanceof Error ? err.message : String(err));
    }
  }

  private mutate(fn: (draft: WorkflowDefinitionModel) => void): void {
    const clone = structuredClone(this.definition());
    fn(clone);
    const formatted = JSON.stringify(clone, null, 2);
    this.definition.set(clone);
    this.rawText.set(formatted);
    this.rawParseError.set(null);
    this.layout.set(layoutWorkflowGraph(clone, this.layout(), false));
  }

  onRawChange(text: string): void {
    this.rawText.set(text);
    try {
      const parsed = JSON.parse(text) as WorkflowDefinitionModel;
      if (!parsed || !Array.isArray(parsed.steps)) throw new Error('Missing "steps" array.');
      this.definition.set(parsed);
      this.rawParseError.set(null);
      this.layout.set(layoutWorkflowGraph(parsed, this.layout(), false));
    } catch (err) {
      this.rawParseError.set(err instanceof Error ? err.message : 'Invalid JSON');
    }
  }

  onStepConnected(ev: { sourceId: string; outcomeKey: string | null; targetId: string }): void {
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

  appendStep(logicalName: string): void {
    const meta = this.discoverySteps().find((d) => d.logicalName === logicalName);
    const stepId = `${logicalName.replace(/[^a-z0-9]/gi, '').slice(0, 8)}-${this.definition().steps.length + 1}`;
    const step: StepDefinitionModel = { id: stepId, stepType: logicalName };
    if (logicalName === 'foreach') {
      step.foreach = '$.items';
      step.runParallel = false;
      step.do = [{ id: `${stepId}-item`, stepType: 'send-notification', inputPath: '$' }];
    } else if (logicalName === 'if') {
      step.if = '$.flag';
      step.do = [{ id: `${stepId}-then`, stepType: 'send-notification', inputPath: '$' }];
    } else if (logicalName === 'while') {
      step.while = '$.keepGoing';
      step.do = [{ id: `${stepId}-iter`, stepType: 'http-call', inputPath: '$.req', outputPath: '$.res' }];
    } else if (logicalName === 'parallel') {
      step.branches = [[{ id: `${stepId}-b1`, stepType: 'send-notification' }]];
    } else if (logicalName === 'delay') {
      step.delay = '00:05:00';
    } else if (logicalName === 'schedule') {
      step.schedule = '00:10:00';
      step.do = [{ id: `${stepId}-sched`, stepType: 'send-notification' }];
    } else if (logicalName === 'recur') {
      step.recur = { every: '00:01:00', until: '$.done' };
      step.do = [{ id: `${stepId}-tick`, stepType: 'send-notification' }];
    } else if (logicalName === 'waitFor') {
      step.waitFor = { event: 'external.ack', key: '$.id' };
      step.outputPath = '$.ack';
    } else if (logicalName === 'publishEvent') {
      step.publishEvent = { event: 'external.ready', key: '$.id' };
    } else {
      step.inputPath = '$';
      step.outputPath = '$.result';
    }
    if (meta?.capabilities.supportsOnError) {
      step.onError = { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'suspend' };
    }

    this.mutate((d) => {
      const prev = d.steps[d.steps.length - 1];
      if (prev && !prev.next && !(prev.outcomes && Object.keys(prev.outcomes).length)) {
        prev.next = stepId;
      }
      d.steps.push(step);
    });
    this.selectedStepId.set(stepId);
  }

  deleteSelectedStep(): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      d.steps = d.steps.filter((s) => s.id !== id);
      for (const s of d.steps) {
        if (s.next === id) delete s.next;
        if (s.default === id) delete s.default;
        if (s.outcomes) {
          for (const [k, v] of Object.entries(s.outcomes)) {
            if (v === id) delete s.outcomes[k];
          }
        }
      }
    });
    this.selectedStepId.set(this.definition().steps[0]?.id ?? null);
  }

  updateStepField(field: 'inputPath' | 'outputPath' | 'next' | 'outcomeFrom' | 'default', val: string): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step) return;
      const clean = val.trim();
      if (!clean || clean === '__none__') delete step[field];
      else step[field] = clean;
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
          step.outcomeFrom = meta.outputEnumFields[0].path;
          step.outcomes = {};
          for (const v of meta.outputEnumFields[0].values) {
            if (fallback) step.outcomes[v] = fallback;
          }
        } else {
          step.outcomeFrom = '$.result';
          step.outcomes = fallback ? { ok: fallback } : {};
        }
      }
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

  toggleOnError(enabled: boolean): void {
    const id = this.selectedStep()?.id;
    if (!id) return;
    this.mutate((d) => {
      const step = d.steps.find((s) => s.id === id);
      if (!step) return;
      if (enabled) step.onError = { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'suspend' };
      else delete step.onError;
    });
  }

  updateMetadata(field: 'displayName' | 'description' | 'category', val: string): void {
    this.mutate((d) => {
      d.metadata[field] = val;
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

  removeEmittedEvent(idx: number): void {
    this.mutate((d) => {
      d.metadata.emittedEvents?.splice(idx, 1);
    });
  }

  autoLayout(): void {
    this.layout.set(layoutWorkflowGraph(this.definition(), {}, true));
  }

  async createWorkflow(model: CreateWorkflowModel): Promise<void> {
    const wf: WorkflowDefinitionModel = {
      id: model.id.trim(),
      version: 1,
      inputLanguage: model.inputLanguage,
      metadata: {
        displayName: model.displayName.trim(),
        description: model.description.trim(),
        category: model.category.trim(),
        emittedEvents: [],
      },
      steps: [
        {
          id: 'step-1',
          stepType: 'http-call',
          inputPath: '$.request',
          outputPath: '$.response',
          onError: { behavior: 'retry', retryInterval: '00:00:30', maxRetries: 2, onExhausted: 'suspend' },
        },
      ],
    };
    try {
      const res = await this.studio.backend().publishDefinition({
        id: wf.id,
        kind: 'Workflow',
        text: JSON.stringify(wf, null, 2),
      });
      await this.studio.refreshDiscovery();
      await this.loadCatalog();
      await this.openWorkflow(res.definition.id, res.definition.version);
      this.studio.notify('success', `Published ${res.definition.id}@v${res.definition.version}`);
    } catch (err) {
      this.studio.notify('error', 'Failed to create workflow', err instanceof Error ? err.message : String(err));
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
        kind: 'Workflow',
        text: this.rawText(),
      });
      this.currentVersion.set(res.definition.version);
      this.publishedSnapshot.set(this.rawText());
      this.publishedHash.set(simpleContentHash(this.rawText()));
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
