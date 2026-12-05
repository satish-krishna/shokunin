import { Component, inject } from '@angular/core';
import { NgIcon } from '@ng-icons/core';
import { SkStatechartFlow } from '@shokunin/ui/flow';
import { SkMonacoEditor } from '@shokunin/ui/monaco';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmDialogImports } from '@spartan-ng/helm/dialog';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmTableImports } from '@spartan-ng/helm/table';
import { HlmCode, HlmH1, HlmMuted } from '@spartan-ng/helm/typography';
import { CreateEntityForm } from '../ui/create-entity-form/create-entity-form';
import { SubmitCommandForm } from '../ui/submit-command-form/submit-command-form';
import { EntitiesViewModel } from './entities.view-model';

@Component({
  selector: 'app-entities',
  providers: [EntitiesViewModel],
  imports: [
    NgIcon,
    HlmBadgeImports,
    HlmButtonImports,
    HlmCardImports,
    HlmDialogImports,
    HlmIconImports,
    HlmInputImports,
    HlmLabelImports,
    HlmSelectImports,
    HlmTableImports,
    HlmCode,
    HlmH1,
    HlmMuted,
    SkStatechartFlow,
    SkMonacoEditor,
    CreateEntityForm,
    SubmitCommandForm,
  ],
  templateUrl: './entities.html',
  styleUrl: './entities.css',
})
export class Entities {
  protected readonly vm = inject(EntitiesViewModel);

  protected readonly statusToString = (val: string) =>
    val === 'all' ? 'All statuses' : val;
}
