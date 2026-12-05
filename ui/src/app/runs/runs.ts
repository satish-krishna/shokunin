import { Component, inject } from '@angular/core';
import { NgIcon } from '@ng-icons/core';
import { SkMonacoEditor } from '@shokunin/ui/monaco';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmInputImports } from '@spartan-ng/helm/input';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmTableImports } from '@spartan-ng/helm/table';
import { HlmCode, HlmH1, HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { RunsViewModel } from './runs.view-model';

@Component({
  selector: 'app-runs',
  providers: [RunsViewModel],
  imports: [
    NgIcon,
    HlmBadgeImports,
    HlmButtonImports,
    HlmCardImports,
    HlmIconImports,
    HlmInputImports,
    HlmLabelImports,
    HlmSelectImports,
    HlmTableImports,
    HlmCode,
    HlmH1,
    HlmMuted,
    HlmSmall,
    SkMonacoEditor,
  ],
  templateUrl: './runs.html',
  styleUrl: './runs.css',
})
export class Runs {
  protected readonly vm = inject(RunsViewModel);

  protected readonly workflowToString = (id: string) => {
    const wf = this.vm.discoveryWorkflows().find((w) => w.id === id);
    return wf ? `${wf.id} — ${wf.displayName}` : id;
  };

  protected inputValue(event: Event): string {
    return (event.target as HTMLInputElement | HTMLTextAreaElement | null)?.value ?? '';
  }
}
