import { Component, computed, input, linkedSignal, output, signal } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { NgIcon } from '@ng-icons/core';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSwitchImports } from '@spartan-ng/helm/switch';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import { HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { submitCommandSchema, type SubmitCommandModel } from '../../core/studio.schemas';
import { formMeta } from '../../forms/zod-meta';

const meta = formMeta(submitCommandSchema);

interface PayloadPair {
  id: number;
  key: string;
  value: string;
}

const project = (v: SubmitCommandModel): SubmitCommandModel => ({
  commandId: v.commandId,
  event: v.event,
  payloadJson: v.payloadJson,
});

const sameValue = (a: SubmitCommandModel, b: SubmitCommandModel) =>
  a.commandId === b.commandId && a.event === b.event && a.payloadJson === b.payloadJson;

function parsePairsFromJson(jsonText: string): PayloadPair[] {
  try {
    const parsed = JSON.parse(jsonText || '{}') as unknown;
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return Object.entries(parsed as Record<string, unknown>).map(([key, val], idx) => ({
        id: idx + 1,
        key,
        value: typeof val === 'string' ? val : JSON.stringify(val),
      }));
    }
  } catch {
    // ignore malformed json
  }
  return [];
}

function coerceDetailValue(raw: string): unknown {
  const trimmed = raw.trim();
  if (trimmed === 'true') return true;
  if (trimmed === 'false') return false;
  if (trimmed !== '' && /^-?\d+(\.\d+)?$/.test(trimmed)) {
    const n = Number(trimmed);
    if (Number.isFinite(n)) return n;
  }
  return raw;
}

@Component({
  selector: 'app-submit-command-form',
  imports: [
    FormRoot,
    FormField,
    NgIcon,
    HlmFieldImports,
    HlmIconImports,
    HlmInputImports,
    HlmLabelImports,
    HlmSwitchImports,
    HlmTextareaImports,
    HlmButtonImports,
    HlmMuted,
    HlmSmall,
  ],
  templateUrl: './submit-command-form.html',
  styleUrl: './submit-command-form.css',
})
export class SubmitCommandForm {
  readonly suggestedEvents = input<readonly string[]>([]);
  readonly initialValue = input<SubmitCommandModel>({
    commandId: 'cmd-1001',
    event: '',
    payloadJson: '{}',
  });
  readonly hasReplay = input<boolean>(false);
  readonly submitCommand = output<SubmitCommandModel>();
  readonly mintNewKey = output<void>();
  readonly replayLast = output<void>();

  private readonly seed = computed(() => project(this.initialValue()), { equal: sameValue });
  protected readonly model = linkedSignal(() => this.seed());
  protected readonly advancedMode = signal(false);
  protected readonly detailPairs = linkedSignal<PayloadPair[]>(() =>
    parsePairsFromJson(this.seed().payloadJson),
  );
  private nextPairId = 100;

  protected readonly cmdForm = form(
    this.model,
    (path) => validateStandardSchema(path, submitCommandSchema),
    {
      submission: {
        action: async (field) => {
          this.submitCommand.emit(field().value());
        },
      },
    },
  );

  protected readonly meta = meta;

  protected pickEvent(ev: string): void {
    this.model.update((m) => ({ ...m, event: ev }));
  }

  protected toggleAdvanced(enabled: boolean): void {
    this.advancedMode.set(enabled);
    if (!enabled) {
      this.detailPairs.set(parsePairsFromJson(this.model().payloadJson));
    }
  }

  protected addDetailPair(): void {
    const next = [...this.detailPairs(), { id: ++this.nextPairId, key: '', value: '' }];
    this.detailPairs.set(next);
  }

  protected updateDetailPair(id: number, field: 'key' | 'value', val: string): void {
    const next = this.detailPairs().map((p) => (p.id === id ? { ...p, [field]: val } : p));
    this.detailPairs.set(next);
    this.syncPairsToJson(next);
  }

  protected removeDetailPair(id: number): void {
    const next = this.detailPairs().filter((p) => p.id !== id);
    this.detailPairs.set(next);
    this.syncPairsToJson(next);
  }

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | null)?.value ?? '';
  }

  private syncPairsToJson(pairs: readonly PayloadPair[]): void {
    const obj: Record<string, unknown> = {};
    for (const pair of pairs) {
      const k = pair.key.trim();
      if (!k) continue;
      obj[k] = coerceDetailValue(pair.value);
    }
    this.model.update((m) => ({ ...m, payloadJson: JSON.stringify(obj, null, 2) }));
  }
}
