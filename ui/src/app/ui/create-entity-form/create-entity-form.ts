import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import {
  createEntitySchema,
  type CreateEntityModel,
} from '../../core/studio.schemas';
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
    HlmFieldImports,
    HlmInputImports,
    HlmTextareaImports,
    HlmSelectImports,
    HlmButtonImports,
  ],
  templateUrl: './create-entity-form.html',
  styleUrl: './create-entity-form.css',
})
export class CreateEntityForm {
  readonly definitions = input<readonly DefinitionOption[]>([]);
  readonly parents = input<readonly DefinitionOption[]>([]);
  readonly initialValue = input<CreateEntityModel>({
    id: '',
    definitionId: '',
    parentId: '',
    dataJson: '{\n  "title": "New item"\n}',
  });
  readonly createEntity = output<CreateEntityModel>();
  readonly cancel = output<void>();

  private readonly seed = computed(() => project(this.initialValue()), { equal: sameValue });
  protected readonly model = linkedSignal(() => this.seed());

  protected readonly entityForm = form(
    this.model,
    (path) => validateStandardSchema(path, createEntitySchema),
    {
      submission: {
        action: async (field) => {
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
}
