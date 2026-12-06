import { Component, computed, input, linkedSignal, output, signal } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmSeparatorImports } from '@spartan-ng/helm/separator';
import { HlmSwitchImports } from '@spartan-ng/helm/switch';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import { HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import type { DataSchemaModel } from '../../core/models';
import {
  buildDefaultDataFromSchema,
  coerceSchemaFieldValue,
  extractSchemaFormFields,
  validateDataAgainstSchema,
  type SchemaFormField,
} from '../../core/schema-form';
import { createEntitySchema, type CreateEntityModel } from '../../core/studio.schemas';
import { formMeta } from '../../forms/zod-meta';

const meta = formMeta(createEntitySchema);

export interface DefinitionOption {
  id: string;
  label: string;
}

const project = (v: CreateEntityModel): CreateEntityModel => ({
  id: v.id,
  definitionId: v.definitionId,
  parentId: v.parentId,
  dataJson: v.dataJson,
});

const sameValue = (a: CreateEntityModel, b: CreateEntityModel) =>
  a.id === b.id
  && a.definitionId === b.definitionId
  && a.parentId === b.parentId
  && a.dataJson === b.dataJson;

@Component({
  selector: 'app-create-entity-form',
  imports: [
    FormRoot,
    FormField,
    HlmBadgeImports,
    HlmFieldImports,
    HlmInputImports,
    HlmLabelImports,
    HlmTextareaImports,
    HlmSelectImports,
    HlmSeparatorImports,
    HlmSwitchImports,
    HlmButtonImports,
    HlmMuted,
    HlmSmall,
  ],
  templateUrl: './create-entity-form.html',
  styleUrl: './create-entity-form.css',
})
export class CreateEntityForm {
  readonly definitions = input<readonly DefinitionOption[]>([]);
  readonly parents = input<readonly DefinitionOption[]>([]);
  readonly dataSchema = input<DataSchemaModel | null>(null);
  readonly initialState = input<string | null>(null);
  readonly initialValue = input<CreateEntityModel>({
    id: '',
    definitionId: '',
    parentId: '',
    dataJson: '{\n  "title": "New item"\n}',
  });
  readonly definitionSelected = output<string>();
  readonly createEntity = output<CreateEntityModel>();
  readonly cancel = output<void>();

  private readonly seed = computed(() => project(this.initialValue()), { equal: sameValue });
  protected readonly model = linkedSignal(() => this.seed());
  protected readonly rawMode = signal(false);
  protected readonly attemptedSubmit = signal(false);

  protected readonly schemaFields = computed(() => extractSchemaFormFields(this.dataSchema()));

  protected readonly parsedData = computed<Record<string, unknown>>(() => {
    try {
      const parsed = JSON.parse(this.model().dataJson || '{}') as unknown;
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        return parsed as Record<string, unknown>;
      }
    } catch {
      // fall through to schema defaults
    }
    return buildDefaultDataFromSchema(this.dataSchema());
  });

  protected readonly schemaErrors = computed(() =>
    validateDataAgainstSchema(this.dataSchema(), this.parsedData()),
  );

  protected readonly entityForm = form(
    this.model,
    (path) => validateStandardSchema(path, createEntitySchema),
    {
      submission: {
        action: async (field) => {
          this.attemptedSubmit.set(true);
          if (!this.rawMode() && this.schemaFields().length > 0 && Object.keys(this.schemaErrors()).length > 0) {
            return;
          }
          this.createEntity.emit(field().value());
        },
      },
    },
  );

  protected readonly meta = meta;
  protected readonly defToString = (value: string) =>
    this.definitions().find((d) => d.id === value)?.label ?? value;
  protected readonly parentToString = (value: string) =>
    this.parents().find((p) => p.id === value)?.label ?? (value || 'None (root entity)');
  protected readonly identityToString = (value: string) => value;

  protected onDefinitionChanged(definitionId: string | null | undefined): void {
    if (!definitionId) return;
    this.attemptedSubmit.set(false);
    this.definitionSelected.emit(definitionId);
  }

  protected mintId(): void {
    const prefix = (this.model().definitionId || 'ent')
      .replace(/[^a-z0-9]+/gi, '-')
      .toLowerCase()
      .slice(0, 12) || 'ent';
    const suffix = Math.random().toString(16).slice(2, 8);
    this.model.update((cur) => ({ ...cur, id: `${prefix}-${suffix}` }));
  }

  protected fieldStringValue(field: SchemaFormField): string {
    const val = this.parsedData()[field.name];
    if (val === undefined || val === null) return '';
    if (field.kind === 'json') {
      return typeof val === 'string' ? val : JSON.stringify(val);
    }
    return String(val);
  }

  protected fieldBoolValue(field: SchemaFormField): boolean {
    return Boolean(this.parsedData()[field.name]);
  }

  protected updateSchemaField(field: SchemaFormField, raw: string | boolean): void {
    const next = { ...this.parsedData() };
    const coerced = coerceSchemaFieldValue(field, raw);
    if (coerced === undefined) {
      delete next[field.name];
    } else {
      next[field.name] = coerced;
    }
    this.model.update((cur) => ({ ...cur, dataJson: JSON.stringify(next, null, 2) }));
  }

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | HTMLTextAreaElement | null)?.value ?? '';
  }
}
