import { Component, computed, input, output, signal } from '@angular/core';
import { NgIcon } from '@ng-icons/core';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmSeparatorImports } from '@spartan-ng/helm/separator';
import { HlmSwitchImports } from '@spartan-ng/helm/switch';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import { HlmCode, HlmH3, HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { slugifyIdentifier } from '../../core/guided-statechart';
import {
  WORKFLOW_FAILURE_PRESETS,
  applyFailurePreset,
  defaultPathsForStep,
  describeContainerStep,
  describeCustomOnError,
  detectFailurePreset,
  isContainerStepType,
  summarizeWorkflowPlainEnglish,
  type WorkflowFailurePresetId,
} from '../../core/guided-workflow';
import type {
  DiscoveryStepModel,
  StepDefinitionModel,
  WorkflowDefinitionModel,
} from '../../core/models';
import type { WorkflowTemplate } from '../../core/templates';

export const WORKFLOW_GUIDED_STEPS = [
  '1. Purpose & Trigger',
  '2. Ordered Steps',
  '3. Routing & Failure',
  '4. Review & Approve',
] as const;

interface GuidedWorkflowStepRow {
  index: number;
  step: StepDefinitionModel;
  meta: DiscoveryStepModel | null;
  displayName: string;
  isContainer: boolean;
  containerSummary: string;
  failurePreset: WorkflowFailurePresetId;
  customOnErrorSummary: string;
  supportsOnError: boolean;
  supportsInputPath: boolean;
  supportsOutputPath: boolean;
  hasBranching: boolean;
  outcomeEntries: { key: string; target: string }[];
  discoveredEnums: readonly string[];
  otherStepIds: readonly string[];
}

@Component({
  selector: 'app-workflow-guided-editor',
  imports: [
    NgIcon,
    HlmBadgeImports,
    HlmButtonImports,
    HlmCardImports,
    HlmFieldImports,
    HlmIconImports,
    HlmInputImports,
    HlmLabelImports,
    HlmSelectImports,
    HlmSeparatorImports,
    HlmSwitchImports,
    HlmTextareaImports,
    HlmCode,
    HlmH3,
    HlmMuted,
    HlmSmall,
  ],
  templateUrl: './workflow-guided-editor.html',
  styleUrl: './workflow-guided-editor.css',
})
export class WorkflowGuidedEditor {
  readonly definitionId = input.required<string>();
  readonly definition = input.required<WorkflowDefinitionModel>();
  readonly isNewDraft = input<boolean>(false);
  readonly canPublish = input<boolean>(true);
  readonly errorCount = input<number>(0);
  readonly step = input<number>(0);
  readonly templates = input<readonly WorkflowTemplate[]>([]);
  readonly discoverySteps = input<readonly DiscoveryStepModel[]>([]);

  readonly stepChange = output<number>();
  readonly definitionIdChange = output<string>();
  readonly definitionChange = output<WorkflowDefinitionModel>();
  readonly applyTemplate = output<string>();
  readonly openVisual = output<void>();
  readonly openRaw = output<void>();
  readonly publish = output<void>();

  protected readonly steps = WORKFLOW_GUIDED_STEPS;
  protected readonly failurePresets = WORKFLOW_FAILURE_PRESETS;
  protected readonly showTechnicalIds = signal(false);
  protected readonly showAdvancedPaths = signal(false);
  protected readonly stepSearch = signal('');

  protected readonly isActivityMode = computed(
    () => (this.definition().metadata?.emittedEvents?.length ?? 0) > 0,
  );

  protected readonly addableSteps = computed(() => {
    const q = this.stepSearch().toLowerCase().trim();
    return this.discoverySteps().filter(
      (s) =>
        !s.capabilities.isContainer &&
        (!q ||
          s.displayName.toLowerCase().includes(q) ||
          s.logicalName.toLowerCase().includes(q) ||
          s.category.toLowerCase().includes(q)),
    );
  });

  protected readonly stepRows = computed<GuidedWorkflowStepRow[]>(() => {
    const def = this.definition();
    const discMap = new Map(this.discoverySteps().map((d) => [d.logicalName.toLowerCase(), d]));
    const allIds = def.steps.map((s) => s.id);
    return def.steps.map((step, index) => {
      const meta = discMap.get(step.stepType.toLowerCase()) ?? null;
      const isContainer = isContainerStepType(step.stepType);
      const failurePreset = detectFailurePreset(step.onError);
      const discoveredEnums = meta?.outputEnumFields?.[0]?.values ?? [];
      const outcomeEntries = Object.entries(step.outcomes ?? {}).map(([key, target]) => ({
        key,
        target,
      }));
      const hasBranching = outcomeEntries.length > 0 || (meta?.capabilities.supportsOutcomes && discoveredEnums.length > 0);
      return {
        index,
        step,
        meta,
        displayName: meta?.displayName ?? step.stepType,
        isContainer,
        containerSummary: isContainer ? describeContainerStep(step) : '',
        failurePreset,
        customOnErrorSummary: describeCustomOnError(step.onError),
        supportsOnError: meta ? meta.capabilities.supportsOnError : !isContainer,
        supportsInputPath: meta ? meta.capabilities.supportsInputPath : false,
        supportsOutputPath: meta ? meta.capabilities.supportsOutputPath : false,
        hasBranching: Boolean(hasBranching),
        outcomeEntries,
        discoveredEnums,
        otherStepIds: allIds.filter((id) => id !== step.id),
      };
    });
  });

  protected readonly summaryBullets = computed(() =>
    summarizeWorkflowPlainEnglish(this.definition(), this.discoverySteps()),
  );

  protected readonly failurePresetToString = (val: string) => {
    if (val === 'custom') return 'Custom policy (preserved)';
    return this.failurePresets.find((p) => p.id === val)?.label ?? val;
  };

  protected readonly nextStepToString = (val: string) =>
    !val || val === '__none__' ? '(end workflow)' : val;

  protected readonly identityToString = (val: string) => val;

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | HTMLTextAreaElement | null)?.value ?? '';
  }

  protected goToStep(next: number): void {
    const clamped = Math.max(0, Math.min(this.steps.length - 1, next));
    this.stepChange.emit(clamped);
  }

  // ---------- Step 1: Purpose & Trigger ----------

  protected updateDisplayName(raw: string): void {
    const clean = raw.trim();
    const prevSlug = slugifyIdentifier(this.definition().metadata?.displayName || this.definition().id);
    const nextSlug = slugifyIdentifier(clean, 'workflow');
    this.emitMutation((draft) => {
      draft.metadata = { ...draft.metadata, displayName: clean };
      if (this.isNewDraft() && (draft.id === 'new-workflow' || draft.id === prevSlug)) {
        draft.id = nextSlug;
      }
    });
    if (this.isNewDraft() && (this.definitionId() === 'new-workflow' || this.definitionId() === prevSlug)) {
      this.definitionIdChange.emit(nextSlug);
    }
  }

  protected updateMetaField(field: 'category' | 'description', raw: string): void {
    this.emitMutation((draft) => {
      draft.metadata = { ...draft.metadata, [field]: raw };
    });
  }

  protected setWorkflowMode(mode: 'activity' | 'standalone'): void {
    this.emitMutation((draft) => {
      if (mode === 'standalone') {
        draft.metadata = { ...draft.metadata, emittedEvents: [] };
      } else if ((draft.metadata.emittedEvents?.length ?? 0) === 0) {
        const prefix = slugifyIdentifier(draft.id, 'task');
        draft.metadata = {
          ...draft.metadata,
          emittedEvents: [
            { event: `${prefix}.succeeded`, description: 'Automation completed successfully.' },
            { event: `${prefix}.failed`, description: 'Automation failed.' },
          ],
        };
      }
    });
  }

  protected addEmittedEvent(): void {
    this.emitMutation((draft) => {
      const list = [...(draft.metadata.emittedEvents ?? [])];
      list.push({ event: `activity.done_${list.length + 1}`, description: '' });
      draft.metadata = { ...draft.metadata, emittedEvents: list };
    });
  }

  protected updateEmittedEvent(idx: number, field: 'event' | 'description', val: string): void {
    this.emitMutation((draft) => {
      const list = [...(draft.metadata.emittedEvents ?? [])];
      if (!list[idx]) return;
      list[idx] = { ...list[idx], [field]: val.trim() };
      draft.metadata = { ...draft.metadata, emittedEvents: list };
    });
  }

  protected removeEmittedEvent(idx: number): void {
    this.emitMutation((draft) => {
      const list = (draft.metadata.emittedEvents ?? []).filter((_, i) => i !== idx);
      draft.metadata = { ...draft.metadata, emittedEvents: list };
    });
  }

  // ---------- Step 2: Ordered Steps ----------

  protected addDiscoveryStep(stepMeta: DiscoveryStepModel): void {
    this.emitMutation((draft) => {
      const existingIds = new Set(draft.steps.map((s) => s.id));
      const base = slugifyIdentifier(stepMeta.logicalName.split('-')[0] || 'step', 'step');
      let n = draft.steps.length + 1;
      let id = `${base}-${n}`;
      while (existingIds.has(id)) {
        n++;
        id = `${base}-${n}`;
      }
      const paths = defaultPathsForStep(id, stepMeta);
      const nextStep: StepDefinitionModel = {
        id,
        stepType: stepMeta.logicalName,
        ...paths,
      };
      const lower = stepMeta.logicalName.toLowerCase();
      if (lower === 'delay') nextStep.delay = '00:05:00';
      if (lower === 'waitfor') nextStep.waitFor = { event: 'external.event', key: '$.id' };
      if (lower === 'publishevent') nextStep.publishEvent = { event: 'external.ready', key: '$.id' };
      if (stepMeta.capabilities.supportsOnError) {
        nextStep.onError = applyFailurePreset('retry3');
      }

      // Auto-chain previous linear terminal step to the newly appended step
      const prev = draft.steps[draft.steps.length - 1];
      if (prev && !prev.next && !prev.outcomes) {
        prev.next = id;
      }
      draft.steps.push(nextStep);
    });
  }

  protected renameStep(index: number, rawId: string): void {
    const newId = slugifyIdentifier(rawId, '');
    const oldId = this.definition().steps[index]?.id;
    if (!newId || !oldId || newId === oldId) return;
    if (this.definition().steps.some((s) => s.id === newId)) return;
    this.emitMutation((draft) => {
      draft.steps[index].id = newId;
      for (const s of draft.steps) {
        if (s.next === oldId) s.next = newId;
        if (s.default === oldId) s.default = newId;
        if (s.onError?.compensateWith === oldId) s.onError.compensateWith = newId;
        if (s.outcomes) {
          for (const [k, v] of Object.entries(s.outcomes)) {
            if (v === oldId) s.outcomes[k] = newId;
          }
        }
      }
    });
  }

  protected moveStep(index: number, delta: -1 | 1): void {
    const target = index + delta;
    const len = this.definition().steps.length;
    if (target < 0 || target >= len) return;
    this.emitMutation((draft) => {
      const [moved] = draft.steps.splice(index, 1);
      draft.steps.splice(target, 0, moved);
    });
  }

  protected removeStep(index: number): void {
    if (this.definition().steps.length <= 1) return;
    const removedId = this.definition().steps[index]?.id;
    this.emitMutation((draft) => {
      draft.steps.splice(index, 1);
      for (const s of draft.steps) {
        if (s.next === removedId) delete s.next;
        if (s.default === removedId) delete s.default;
        if (s.outcomes) {
          for (const [k, v] of Object.entries(s.outcomes)) {
            if (v === removedId) delete s.outcomes[k];
          }
        }
      }
    });
  }

  protected updateStepField(
    index: number,
    field: 'inputPath' | 'outputPath' | 'delay',
    raw: string,
  ): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      const clean = raw.trim();
      if (clean) s[field] = clean;
      else delete s[field];
    });
  }

  protected updateWaitFor(index: number, field: 'event' | 'key', raw: string): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      s.waitFor = { event: s.waitFor?.event ?? '', key: s.waitFor?.key ?? '', [field]: raw.trim() };
    });
  }

  protected updatePublishEvent(index: number, field: 'event' | 'key', raw: string): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      s.publishEvent = {
        event: s.publishEvent?.event ?? '',
        key: s.publishEvent?.key ?? '',
        [field]: raw.trim(),
      };
    });
  }

  // ---------- Step 3: Routing & Failure ----------

  protected setStepFailurePreset(index: number, presetId: string): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      const nextOnError = applyFailurePreset(presetId as WorkflowFailurePresetId, s.onError);
      if (nextOnError) s.onError = nextOnError;
      else delete s.onError;
    });
  }

  protected setStepNext(index: number, target: string): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      delete s.outcomes;
      delete s.outcomeFrom;
      delete s.default;
      if (!target || target === '__none__') delete s.next;
      else s.next = target;
    });
  }

  protected enableBranchingFromEnums(row: GuidedWorkflowStepRow): void {
    const defaultTarget = row.otherStepIds[0] ?? '';
    if (!defaultTarget) return;
    this.emitMutation((draft) => {
      const s = draft.steps[row.index];
      if (!s) return;
      delete s.next;
      s.outcomeFrom = s.outcomeFrom || row.meta?.defaultOutcomePath || '$.outcome';
      const outcomes: Record<string, string> = {};
      for (const val of row.discoveredEnums) {
        outcomes[val] = s.outcomes?.[val] || defaultTarget;
      }
      s.outcomes = outcomes;
    });
  }

  protected updateOutcomeTarget(index: number, outcomeKey: string, target: string): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      if (!s.outcomes) s.outcomes = {};
      s.outcomes[outcomeKey] = target;
    });
  }

  protected switchToLinear(index: number): void {
    this.emitMutation((draft) => {
      const s = draft.steps[index];
      if (!s) return;
      delete s.outcomes;
      delete s.outcomeFrom;
      delete s.default;
      const nextSibling = draft.steps[index + 1]?.id;
      if (nextSibling) s.next = nextSibling;
    });
  }

  private emitMutation(fn: (draft: WorkflowDefinitionModel) => void): void {
    const clone = structuredClone(this.definition());
    fn(clone);
    this.definitionChange.emit(clone);
  }
}
