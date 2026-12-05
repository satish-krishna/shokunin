import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, form, validateStandardSchema } from '@angular/forms/signals';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { connectionSchema, type ConnectionModel } from '../../core/studio.schemas';
import { formMeta } from '../../forms/zod-meta';

const meta = formMeta(connectionSchema);

const project = (v: ConnectionModel): ConnectionModel => ({
  baseUrl: v.baseUrl,
  token: v.token,
});

const sameValue = (a: ConnectionModel, b: ConnectionModel) =>
  a.baseUrl === b.baseUrl && a.token === b.token;

@Component({
  selector: 'app-connection-form',
  imports: [FormRoot, FormField, HlmFieldImports, HlmInputImports, HlmButtonImports],
  templateUrl: './connection-form.html',
  styleUrl: './connection-form.css',
})
export class ConnectionForm {
  readonly initialValue = input<ConnectionModel>({
    baseUrl: 'http://127.0.0.1:5055',
    token: '',
  });
  readonly demoAvailable = input<boolean>(false);
  readonly connectLive = output<ConnectionModel>();
  readonly useDemo = output<void>();

  private readonly seed = computed(() => project(this.initialValue()), { equal: sameValue });
  protected readonly model = linkedSignal(() => this.seed());

  protected readonly connForm = form(
    this.model,
    (path) => validateStandardSchema(path, connectionSchema),
    {
      submission: {
        action: async (field) => {
          this.connectLive.emit(field().value());
        },
      },
    },
  );

  protected readonly meta = meta;
}
