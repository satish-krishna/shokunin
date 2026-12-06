import { Component, inject } from '@angular/core';
import { NgIcon } from '@ng-icons/core';
import { SkWorkflowFlow } from '@shokunin/ui/flow';
import { SkMonacoDiff, SkMonacoEditor } from '@shokunin/ui/monaco';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmDialogImports } from '@spartan-ng/helm/dialog';
import { HlmFieldImports } from '@spartan-ng/helm/field';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmSeparatorImports } from '@spartan-ng/helm/separator';
import { HlmSwitchImports } from '@spartan-ng/helm/switch';
import { HlmTextareaImports } from '@spartan-ng/helm/textarea';
import { HlmCode, HlmH1, HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { CreateWorkflowForm } from '../ui/create-workflow-form/create-workflow-form';
import { WorkflowsViewModel } from './workflows.view-model';

@Component({
  selector: 'app-workflows',
  providers: [WorkflowsViewModel],
  imports: [
    NgIcon,
    HlmBadgeImports,
    HlmButtonImports,
    HlmCardImports,
    HlmDialogImports,
    HlmFieldImports,
    HlmIconImports,
    HlmInputImports,
    HlmLabelImports,
    HlmSelectImports,
    HlmSeparatorImports,
    HlmSwitchImports,
    HlmTextareaImports,
    HlmCode,
    HlmH1,
    HlmMuted,
    HlmSmall,
    SkWorkflowFlow,
    SkMonacoEditor,
    SkMonacoDiff,
    CreateWorkflowForm,
  ],
  templateUrl: './workflows.html',
  styleUrl: './workflows.css',
})
export class Workflows {
  protected readonly vm = inject(WorkflowsViewModel);

  protected readonly nextStepToString = (val: string) =>
    !val || val === '__none__' ? '(end workflow)' : val;

  protected readonly optionalStepToString = (val: string) =>
    !val || val === '__none__' ? '(none)' : val;

  protected readonly stepTypeToString = (val: string) => {
    const found = this.vm.discoverySteps().find((s) => s.logicalName === val);
    return found ? `${found.displayName} (${found.logicalName})` : val;
  };

  protected readonly identityToString = (val: string) => val;

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | HTMLTextAreaElement | null)?.value ?? '';
  }
}
