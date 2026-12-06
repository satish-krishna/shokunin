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
import {
  GUARD_OPERATORS,
  HIERARCHY_GUARD_PRESETS,
  compileGuardModel,
  formatSlaDuration,
  keyifyIdentifier,
  parseGuardExpression,
  parseSlaDuration,
  slugifyIdentifier,
  summarizeStatechartPlainEnglish,
  type GuardCombinator,
  type GuardOperator,
  type GuidedGuardClause,
  type ParsedGuard,
  type SlaUnit,
} from '../../core/guided-statechart';
import type {
  DiscoveryWorkflowModel,
  JsonSchemaProperty,
  StateDefinitionModel,
  StatechartDefinitionModel,
} from '../../core/models';
import type { StatechartTemplate } from '../../core/templates';

export const STATECHART_GUIDED_STEPS = [
  '1. Basics',
  '2. Data Fields',
  '3. Stages & Timers',
  '4. Rules & Routing',
  '5. Review & Approve',
] as const;

type FriendlyFieldType = 'string' | 'number' | 'integer' | 'boolean' | 'enum';
type StageKind = 'human' | 'automated' | 'terminal';

interface GuidedFieldRow {
  name: string;
  type: FriendlyFieldType;
  required: boolean;
  description: string;
  enumText: string;
}

interface GuidedStageRow {
  name: string;
  isInitial: boolean;
  kind: StageKind;
  activity: string;
  slaStandard: boolean;
  slaAmount: string;
  slaUnit: SlaUnit;
  slaRaw: string;
  slaTarget: string;
  emittedEvents: readonly string[];
  handledEvents: ReadonlySet<string>;
}

interface GuidedRuleRow {
  key: string;
  from: string;
  event: string;
  branchIndex: number;
  to: string;
  guard: ParsedGuard;
  rawWhen: string;
}

@Component({
  selector: 'app-statechart-guided-editor',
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
  templateUrl: './statechart-guided-editor.html',
  styleUrl: './statechart-guided-editor.css',
})
export class StatechartGuidedEditor {
  readonly definitionId = input.required<string>();
  readonly definition = input.required<StatechartDefinitionModel>();
  readonly isNewDraft = input<boolean>(false);
  readonly canPublish = input<boolean>(true);
  readonly errorCount = input<number>(0);
  readonly step = input<number>(0);
  readonly templates = input<readonly StatechartTemplate[]>([]);
  readonly discoveryWorkflows = input<readonly DiscoveryWorkflowModel[]>([]);

  readonly stepChange = output<number>();
  readonly definitionIdChange = output<string>();
  readonly definitionChange = output<StatechartDefinitionModel>();
  readonly applyTemplate = output<string>();
  readonly openVisual = output<void>();
  readonly openRaw = output<void>();
  readonly publish = output<void>();

  protected readonly steps = STATECHART_GUIDED_STEPS;
  protected readonly guardOperators = GUARD_OPERATORS;
  protected readonly hierarchyPresets = HIERARCHY_GUARD_PRESETS;
  protected readonly showTechnicalIds = signal(false);

  protected readonly stateNames = computed(() => Object.keys(this.definition().states ?? {}));

  protected readonly nonTerminalStateNames = computed(() =>
    this.stateNames().filter((n) => !this.definition().states[n]?.terminal),
  );

  protected readonly fieldRows = computed<GuidedFieldRow[]>(() => {
    const props = this.definition().dataSchema?.properties ?? {};
    const req = new Set(this.definition().dataSchema?.required ?? []);
    return Object.entries(props).map(([name, spec]) => {
      const hasEnum = Array.isArray(spec?.enum) && spec.enum.length > 0;
      const rawType = spec?.type ?? 'string';
      const type: FriendlyFieldType = hasEnum
        ? 'enum'
        : rawType === 'number' || rawType === 'integer' || rawType === 'boolean'
          ? rawType
          : 'string';
      return {
        name,
        type,
        required: req.has(name),
        description: spec?.description ?? '',
        enumText: (spec?.enum ?? []).join(', '),
      };
    });
  });

  protected readonly fieldNames = computed(() => this.fieldRows().map((f) => f.name));

  protected readonly stageRows = computed<GuidedStageRow[]>(() => {
    const def = this.definition();
    const workflows = this.discoveryWorkflows();
    return Object.entries(def.states ?? {}).map(([name, st]) => {
      const kind: StageKind = st.terminal ? 'terminal' : st.activity ? 'automated' : 'human';
      const sla = parseSlaDuration(st.deadline?.after);
      const emitName = st.deadline?.emit ?? '';
      const slaTarget = emitName ? (st.on?.[emitName]?.[0]?.to ?? '') : '';
      const wf = st.activity ? workflows.find((w) => w.id === st.activity) : undefined;
      return {
        name,
        isInitial: def.initial === name,
        kind,
        activity: st.activity ?? '',
        slaStandard: sla.isStandard,
        slaAmount: sla.amount,
        slaUnit: sla.unit,
        slaRaw: sla.raw,
        slaTarget,
        emittedEvents: (wf?.emittedEvents ?? []).map((e) => e.event),
        handledEvents: new Set(Object.keys(st.on ?? {})),
      };
    });
  });

  protected readonly ruleRows = computed<GuidedRuleRow[]>(() => {
    const def = this.definition();
    const rows: GuidedRuleRow[] = [];
    for (const [from, st] of Object.entries(def.states ?? {})) {
      if (st.terminal) continue;
      for (const [event, transitions] of Object.entries(st.on ?? {})) {
        // Deadline escalation transitions are managed cleanly on Step 3 (Stages & Timers)
        if (st.deadline?.emit && event === st.deadline.emit) continue;
        transitions.forEach((tr, branchIndex) => {
          rows.push({
            key: `${from}|${event}|${branchIndex}`,
            from,
            event,
            branchIndex,
            to: tr.to,
            guard: parseGuardExpression(tr.when, def.dataSchema),
            rawWhen: tr.when ?? '',
          });
        });
      }
    }
    return rows;
  });

  protected readonly summaryBullets = computed(() =>
    summarizeStatechartPlainEnglish(this.definition()),
  );

  protected readonly fieldTypeToString = (val: string) => {
    const map: Record<string, string> = {
      string: 'Text',
      number: 'Number / Currency',
      integer: 'Whole Number',
      boolean: 'Yes / No',
      enum: 'Picklist (Choices)',
    };
    return map[val] ?? val;
  };

  protected readonly stageKindToString = (val: string) => {
    const map: Record<string, string> = {
      human: 'Waiting on Person (Manual)',
      automated: 'Automated Workflow',
      terminal: 'Final / Completed Stage',
    };
    return map[val] ?? val;
  };

  protected readonly slaUnitToString = (val: string) => {
    const map: Record<string, string> = { M: 'minutes', H: 'hours', D: 'days' };
    return map[val] ?? val;
  };

  protected readonly workflowToString = (val: string) => {
    if (!val || val === '__none__') return 'Select workflow...';
    const found = this.discoveryWorkflows().find((w) => w.id === val);
    return found ? `${found.displayName} (${found.id})` : val;
  };

  protected readonly optionalStageToString = (val: string) =>
    !val || val === '__none__' ? '(no escalation)' : val;

  protected readonly operatorToString = (val: string) =>
    this.guardOperators.find((o) => o.value === val)?.label ?? val;

  protected readonly combinatorToString = (val: string) =>
    val === 'or' ? 'ANY condition matches' : 'ALL conditions match';

  protected readonly guardModeToString = (val: string) => {
    const map: Record<string, string> = {
      none: 'Always (no condition)',
      structured: 'When data fields match',
      preset: 'Hierarchy rule (child items)',
      custom: 'Custom JMESPath (preserved)',
    };
    return map[val] ?? val;
  };

  protected readonly presetToString = (val: string) =>
    this.hierarchyPresets.find((p) => p.id === val)?.label ?? val;

  protected readonly identityToString = (val: string) => val;

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | HTMLTextAreaElement | null)?.value ?? '';
  }

  protected goToStep(next: number): void {
    const clamped = Math.max(0, Math.min(this.steps.length - 1, next));
    this.stepChange.emit(clamped);
  }

  // ---------- Step 1: Basics ----------

  protected updateDisplayName(raw: string): void {
    const clean = raw.trim();
    const prevSlug = slugifyIdentifier(this.definition().metadata?.displayName || this.definition().entityType);
    const nextSlug = slugifyIdentifier(clean, 'item');
    this.emitMutation((draft) => {
      draft.metadata = { ...(draft.metadata ?? {}), displayName: clean };
      if (this.isNewDraft() && (draft.entityType === 'item' || draft.entityType === prevSlug)) {
        draft.entityType = nextSlug;
      }
    });
    if (this.isNewDraft() && (this.definitionId() === 'new-lifecycle' || this.definitionId() === prevSlug)) {
      this.definitionIdChange.emit(nextSlug);
    }
  }

  protected updateMetaField(field: 'category' | 'description', raw: string): void {
    this.emitMutation((draft) => {
      draft.metadata = { ...(draft.metadata ?? {}), [field]: raw };
    });
  }

  protected updateEntityType(raw: string): void {
    const clean = raw.trim();
    if (!clean) return;
    this.emitMutation((draft) => {
      draft.entityType = clean;
    });
  }

  // ---------- Step 2: Data Fields ----------

  protected addField(): void {
    this.emitMutation((draft) => {
      if (!draft.dataSchema) draft.dataSchema = { type: 'object', properties: {}, required: [] };
      if (!draft.dataSchema.properties) draft.dataSchema.properties = {};
      let n = Object.keys(draft.dataSchema.properties).length + 1;
      let key = `field_${n}`;
      while (draft.dataSchema.properties[key]) {
        n++;
        key = `field_${n}`;
      }
      draft.dataSchema.properties[key] = { type: 'string', description: '' };
    });
  }

  protected renameField(oldName: string, rawNew: string): void {
    const newName = keyifyIdentifier(rawNew, oldName);
    if (!newName || newName === oldName) return;
    this.emitMutation((draft) => {
      const props = draft.dataSchema?.properties;
      if (!props || props[newName]) return;
      const rebuilt: Record<string, JsonSchemaProperty> = {};
      for (const [k, v] of Object.entries(props)) {
        rebuilt[k === oldName ? newName : k] = v;
      }
      draft.dataSchema!.properties = rebuilt;
      if (draft.dataSchema?.required) {
        draft.dataSchema.required = draft.dataSchema.required.map((r) => (r === oldName ? newName : r));
      }
    });
  }

  protected updateFieldType(name: string, nextType: string): void {
    this.emitMutation((draft) => {
      const spec = draft.dataSchema?.properties?.[name];
      if (!spec) return;
      if (nextType === 'enum') {
        spec.type = 'string';
        if (!spec.enum || spec.enum.length === 0) {
          spec.enum = ['Option 1', 'Option 2'];
        }
      } else {
        spec.type = nextType;
        delete spec.enum;
      }
    });
  }

  protected toggleFieldRequired(name: string, required: boolean): void {
    this.emitMutation((draft) => {
      if (!draft.dataSchema) return;
      const set = new Set(draft.dataSchema.required ?? []);
      if (required) set.add(name);
      else set.delete(name);
      draft.dataSchema.required = [...set];
    });
  }

  protected updateFieldDescription(name: string, description: string): void {
    this.emitMutation((draft) => {
      const spec = draft.dataSchema?.properties?.[name];
      if (!spec) return;
      if (description.trim()) spec.description = description.trim();
      else delete spec.description;
    });
  }

  protected updateFieldEnum(name: string, raw: string): void {
    const vals = raw
      .split(',')
      .map((s) => s.trim())
      .filter(Boolean);
    this.emitMutation((draft) => {
      const spec = draft.dataSchema?.properties?.[name];
      if (!spec) return;
      spec.enum = vals.length > 0 ? vals : ['Option 1'];
    });
  }

  protected removeField(name: string): void {
    this.emitMutation((draft) => {
      if (draft.dataSchema?.properties) delete draft.dataSchema.properties[name];
      if (draft.dataSchema?.required) {
        draft.dataSchema.required = draft.dataSchema.required.filter((r) => r !== name);
      }
    });
  }

  // ---------- Step 3: Stages & Timers ----------

  protected addStage(): void {
    this.emitMutation((draft) => {
      let n = Object.keys(draft.states).length + 1;
      let name = `stage_${n}`;
      while (draft.states[name]) {
        n++;
        name = `stage_${n}`;
      }
      draft.states[name] = { on: {} };
    });
  }

  protected renameStage(oldName: string, rawNew: string): void {
    const newName = keyifyIdentifier(rawNew, oldName);
    if (!newName || newName === oldName || this.definition().states[newName]) return;
    this.emitMutation((draft) => {
      const rebuilt: Record<string, StateDefinitionModel> = {};
      for (const [k, v] of Object.entries(draft.states)) {
        const mappedKey = k === oldName ? newName : k;
        const nextOn: Record<string, { when?: string; to: string }[]> = {};
        for (const [ev, list] of Object.entries(v.on ?? {})) {
          nextOn[ev] = list.map((tr) => ({ ...tr, to: tr.to === oldName ? newName : tr.to }));
        }
        rebuilt[mappedKey] = { ...v, on: nextOn };
      }
      draft.states = rebuilt;
      if (draft.initial === oldName) draft.initial = newName;
    });
  }

  protected setInitialStage(name: string): void {
    this.emitMutation((draft) => {
      draft.initial = name;
      // Rule C22: Initial state cannot declare an activity or be terminal
      if (draft.states[name]) {
        delete draft.states[name].activity;
        delete draft.states[name].terminal;
      }
    });
  }

  protected updateStageKind(name: string, kind: string): void {
    this.emitMutation((draft) => {
      const st = draft.states[name];
      if (!st) return;
      if (kind === 'terminal') {
        st.terminal = true;
        delete st.activity;
        delete st.deadline;
        st.on = {};
      } else if (kind === 'automated') {
        delete st.terminal;
        if (draft.initial === name) return;
        st.activity = st.activity || this.discoveryWorkflows()[0]?.id || 'activity-workflow';
      } else {
        delete st.terminal;
        delete st.activity;
      }
    });
  }

  protected updateStageActivity(name: string, workflowId: string): void {
    this.emitMutation((draft) => {
      const st = draft.states[name];
      if (!st) return;
      if (!workflowId || workflowId === '__none__') delete st.activity;
      else st.activity = workflowId;
    });
  }

  protected wireEmittedEvent(stageName: string, eventName: string): void {
    this.emitMutation((draft) => {
      const st = draft.states[stageName];
      if (!st) return;
      if (!st.on) st.on = {};
      if (!st.on[eventName]) {
        const target = Object.keys(draft.states).find((n) => n !== stageName) ?? stageName;
        st.on[eventName] = [{ to: target }];
      }
    });
  }

  protected updateStageSla(stageName: string, amount: string, unit: SlaUnit, target: string): void {
    const cleanTarget = target === '__none__' ? '' : target;
    const iso = formatSlaDuration(amount, unit);
    this.emitMutation((draft) => {
      const st = draft.states[stageName];
      if (!st) return;
      const oldEmit = st.deadline?.emit;
      if (!iso) {
        if (oldEmit && st.on?.[oldEmit]) {
          delete st.on[oldEmit];
        }
        delete st.deadline;
        return;
      }
      const emit = oldEmit || `${stageName}.timed_out`;
      st.deadline = { after: iso, emit };
      if (!st.on) st.on = {};
      if (cleanTarget) {
        st.on[emit] = [{ to: cleanTarget }];
      } else if (st.on[emit]) {
        delete st.on[emit];
      }
    });
  }

  protected removeStage(name: string): void {
    if (this.stateNames().length <= 1) return;
    this.emitMutation((draft) => {
      delete draft.states[name];
      const remaining = Object.keys(draft.states);
      if (draft.initial === name) {
        draft.initial = remaining[0] ?? '';
        if (draft.initial && draft.states[draft.initial]) {
          delete draft.states[draft.initial].activity;
        }
      }
      for (const st of Object.values(draft.states)) {
        for (const [ev, list] of Object.entries(st.on ?? {})) {
          const kept = list.filter((tr) => tr.to !== name);
          if (kept.length === 0) delete st.on[ev];
          else st.on[ev] = kept;
        }
      }
    });
  }

  // ---------- Step 4: Rules & Routing ----------

  protected addRule(): void {
    const from = this.nonTerminalStateNames()[0] ?? this.stateNames()[0];
    if (!from) return;
    const to = this.stateNames().find((n) => n !== from) ?? from;
    const prefix = slugifyIdentifier(this.definition().entityType, 'item');
    this.emitMutation((draft) => {
      const st = draft.states[from];
      if (!st) return;
      if (!st.on) st.on = {};
      let ev = `${prefix}.updated`;
      let n = 2;
      while (st.on[ev]) {
        ev = `${prefix}.action_${n}`;
        n++;
      }
      st.on[ev] = [{ to }];
    });
  }

  protected updateRuleFrom(rule: GuidedRuleRow, newFrom: string): void {
    if (!newFrom || newFrom === rule.from) return;
    this.emitMutation((draft) => {
      const oldList = draft.states[rule.from]?.on?.[rule.event];
      const targetState = draft.states[newFrom];
      if (!oldList || !targetState) return;
      const [moved] = oldList.splice(rule.branchIndex, 1);
      if (!moved) return;
      if (oldList.length === 0) delete draft.states[rule.from].on[rule.event];
      if (!targetState.on) targetState.on = {};
      if (!targetState.on[rule.event]) targetState.on[rule.event] = [];
      targetState.on[rule.event].push(moved);
    });
  }

  protected updateRuleEvent(rule: GuidedRuleRow, rawEvent: string): void {
    const nextEvent = rawEvent.trim();
    if (!nextEvent || nextEvent === rule.event) return;
    this.emitMutation((draft) => {
      const st = draft.states[rule.from];
      const oldList = st?.on?.[rule.event];
      if (!st || !oldList) return;
      const [moved] = oldList.splice(rule.branchIndex, 1);
      if (!moved) return;
      if (oldList.length === 0) delete st.on[rule.event];
      if (!st.on[nextEvent]) st.on[nextEvent] = [];
      st.on[nextEvent].push(moved);
    });
  }

  protected updateRuleTarget(rule: GuidedRuleRow, nextTarget: string): void {
    this.emitMutation((draft) => {
      const tr = draft.states[rule.from]?.on?.[rule.event]?.[rule.branchIndex];
      if (tr) tr.to = nextTarget;
    });
  }

  protected setRuleGuardMode(rule: GuidedRuleRow, mode: string): void {
    if (mode === 'none') {
      this.applyRuleGuard(rule, { kind: 'none' });
    } else if (mode === 'preset') {
      const first = this.hierarchyPresets[0];
      this.applyRuleGuard(rule, { kind: 'preset', presetId: first.id, raw: first.expression });
    } else if (mode === 'structured') {
      const defaultField = this.fieldNames()[0] ?? 'title';
      this.applyRuleGuard(rule, {
        kind: 'structured',
        combinator: 'and',
        clauses: [{ field: defaultField, operator: '==', value: '' }],
      });
    }
  }

  protected setRulePreset(rule: GuidedRuleRow, presetId: string): void {
    const found = this.hierarchyPresets.find((p) => p.id === presetId);
    if (!found) return;
    this.applyRuleGuard(rule, { kind: 'preset', presetId: found.id, raw: found.expression });
  }

  protected setRuleCombinator(rule: GuidedRuleRow, combinator: string): void {
    if (rule.guard.kind !== 'structured') return;
    const nextComb: GuardCombinator = combinator === 'or' ? 'or' : 'and';
    this.applyRuleGuard(rule, { ...rule.guard, combinator: nextComb });
  }

  protected addRuleClause(rule: GuidedRuleRow): void {
    if (rule.guard.kind !== 'structured') return;
    const defaultField = this.fieldNames()[0] ?? 'title';
    this.applyRuleGuard(rule, {
      ...rule.guard,
      clauses: [...rule.guard.clauses, { field: defaultField, operator: '==', value: '' }],
    });
  }

  protected updateRuleClause(
    rule: GuidedRuleRow,
    clauseIdx: number,
    patch: Partial<GuidedGuardClause>,
  ): void {
    if (rule.guard.kind !== 'structured') return;
    const clauses = rule.guard.clauses.map((c, idx) => (idx === clauseIdx ? { ...c, ...patch } : c));
    this.applyRuleGuard(rule, { ...rule.guard, clauses });
  }

  protected removeRuleClause(rule: GuidedRuleRow, clauseIdx: number): void {
    if (rule.guard.kind !== 'structured') return;
    const clauses = rule.guard.clauses.filter((_, idx) => idx !== clauseIdx);
    this.applyRuleGuard(
      rule,
      clauses.length === 0 ? { kind: 'none' } : { ...rule.guard, clauses },
    );
  }

  protected removeRule(rule: GuidedRuleRow): void {
    this.emitMutation((draft) => {
      const list = draft.states[rule.from]?.on?.[rule.event];
      if (!list) return;
      list.splice(rule.branchIndex, 1);
      if (list.length === 0) delete draft.states[rule.from].on[rule.event];
    });
  }

  protected operatorCast(value: string): GuardOperator {
    return value as GuardOperator;
  }

  protected slaUnitCast(value: string): SlaUnit {
    return (value === 'M' || value === 'D' ? value : 'H') as SlaUnit;
  }

  private applyRuleGuard(rule: GuidedRuleRow, nextGuard: ParsedGuard): void {
    const compiled = compileGuardModel(nextGuard, this.definition().dataSchema);
    this.emitMutation((draft) => {
      const tr = draft.states[rule.from]?.on?.[rule.event]?.[rule.branchIndex];
      if (!tr) return;
      if (compiled) tr.when = compiled;
      else delete tr.when;
    });
  }

  private emitMutation(fn: (draft: StatechartDefinitionModel) => void): void {
    const clone = structuredClone(this.definition());
    fn(clone);
    this.definitionChange.emit(clone);
  }
}
