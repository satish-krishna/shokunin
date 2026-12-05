import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmInputImports } from '@spartan-ng/helm/input';
import {
  createStatechartSchema,
  type CreateStatechartModel,
} from '../../core/studio.schemas';
import { formMeta } from '../../forms/zod-meta';

const meta = formMeta(createStatechartSchema);

const project = (v: CreateStatechartModel): CreateStatechartModel => ({
  id: v.id,
  entityType: v.entityType,
  displayName: v.displayName,
});

const sameValue = (a: CreateStatechartModel, b: CreateStatechartModel) =>
  a.id === b.id && a.entityType === b.entityType && a.displayName === b.displayName;

@Component({
  selector: 'app-create-statechart-form',
  imports: [FormRoot, FormField, HlmFieldImports, HlmInputImports, HlmButtonImports],
  templateUrl: './create-statechart-form.html',
  styleUrl: './create-statechart-form.css',
})
export class CreateStatechartForm {
  readonly initialValue = input<CreateStatechartModel>({
    id: '',
    entityType: '',
    displayName: '',
  });
  readonly saveDefinition = output<CreateStatechartModel>();
  readonly cancel = output<void>();

  private readonly seed = computed(() => project(this.initialValue()), { equal: sameValue });
  protected readonly model = linkedSignal(() => this.seed());

  protected readonly scForm = form(
    this.model,
    (path) => validateStandardSchema(path, createStatechartSchema),
    {
      submission: {
        action: async (field) => {
          this.saveDefinition.emit(field().value());
        },
      },
    },
  );

  protected readonly meta = meta;
}
