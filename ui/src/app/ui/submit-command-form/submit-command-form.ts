import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import {
  submitCommandSchema,
  type SubmitCommandModel,
} from '../../core/studio.schemas';
import { formMeta } from '../../forms/zod-meta';

const meta = formMeta(submitCommandSchema);

const project = (v: SubmitCommandModel): SubmitCommandModel => ({
  commandId: v.commandId,
  event: v.event,
  payloadJson: v.payloadJson,
});

const sameValue = (a: SubmitCommandModel, b: SubmitCommandModel) =>
  a.commandId === b.commandId && a.event === b.event && a.payloadJson === b.payloadJson;

@Component({
  selector: 'app-submit-command-form',
  imports: [
    FormRoot,
    FormField,
    HlmFieldImports,
    HlmInputImports,
    HlmTextareaImports,
    HlmButtonImports,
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
}
