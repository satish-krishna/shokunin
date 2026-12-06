import { Component, inject } from '@angular/core';
import { NgIcon } from '@ng-icons/core';
import { SkStatechartFlow } from '@shokunin/ui/flow';
import { SkMonacoDiff, SkMonacoEditor } from '@shokunin/ui/monaco';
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
import { HlmCode, HlmH1, HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { StatechartGuidedEditor } from '../ui/statechart-guided-editor/statechart-guided-editor';
import { StatechartsViewModel } from './statecharts.view-model';

@Component({
  selector: 'app-statecharts',
  providers: [StatechartsViewModel],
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
    HlmH1,
    HlmMuted,
    HlmSmall,
    SkStatechartFlow,
    SkMonacoEditor,
    SkMonacoDiff,
    StatechartGuidedEditor,
  ],
  templateUrl: './statecharts.html',
  styleUrl: './statecharts.css',
})
export class Statecharts {
  protected readonly vm = inject(StatechartsViewModel);

  protected readonly activityToString = (val: string) => {
    if (!val || val === '__none__') return 'None (human-gated)';
    const wf = this.vm.discoveryWorkflows().find((w) => w.id === val);
    return wf ? `${wf.id} — ${wf.displayName}` : val;
  };

  protected readonly identityToString = (val: string) => val;

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | HTMLTextAreaElement | null)?.value ?? '';
  }
}
