import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import {
  createWorkflowSchema,
  type CreateWorkflowModel,
} from '../../core/studio.schemas';
import type { FormFieldMeta } from '../../forms/form-field-meta';
import { formMeta } from '../../forms/zod-meta';

const meta = formMeta(createWorkflowSchema);
const LANG_OPTIONS: NonNullable<FormFieldMeta['options']> = meta['inputLanguage'].options ?? [];

const project = (v: CreateWorkflowModel): CreateWorkflowModel => ({
  id: v.id,
  displayName: v.displayName,
  description: v.description,
  category: v.category,
  inputLanguage: v.inputLanguage,
});

const sameValue = (a: CreateWorkflowModel, b: CreateWorkflowModel) =>
  a.id === b.id &&
  a.displayName === b.displayName &&
  a.description === b.description &&
  a.category === b.category &&
  a.inputLanguage === b.inputLanguage;

@Component({
  selector: 'app-create-workflow-form',
  imports: [
    FormRoot,
    FormField,
    HlmFieldImports,
    HlmInputImports,
    HlmTextareaImports,
    HlmSelectImports,
    HlmButtonImports,
  ],
  templateUrl: './create-workflow-form.html',
  styleUrl: './create-workflow-form.css',
})
export class CreateWorkflowForm {
  readonly initialValue = input<CreateWorkflowModel>({
    id: '',
    displayName: '',
    description: '',
    category: 'General',
    inputLanguage: 'jsonpath',
  });
  readonly saveWorkflow = output<CreateWorkflowModel>();
  readonly cancel = output<void>();

  private readonly seed = computed(() => project(this.initialValue()), { equal: sameValue });
  protected readonly model = linkedSignal(() => this.seed());

  protected readonly wfForm = form(
    this.model,
    (path) => validateStandardSchema(path, createWorkflowSchema),
    {
      submission: {
        action: async (field) => {
          this.saveWorkflow.emit(field().value());
        },
      },
    },
  );

  protected readonly meta = meta;
  protected readonly langOptions = LANG_OPTIONS;
  protected readonly langToString = (value: string) =>
    LANG_OPTIONS.find((opt) => opt.value === value)?.label ?? value;
}
