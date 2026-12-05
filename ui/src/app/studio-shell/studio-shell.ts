import { Component, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { NgIcon } from '@ng-icons/core';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmIconImports } from '@spartan-ng/helm/icon';
import { HlmSeparator } from '@spartan-ng/helm/separator';
import { HlmMuted, HlmSmall } from '@spartan-ng/helm/typography';
import { StudioShellViewModel } from './studio-shell.view-model';

@Component({
  selector: 'app-studio-shell',
  providers: [StudioShellViewModel],
  imports: [
    RouterOutlet,
    RouterLink,
    RouterLinkActive,
    NgIcon,
    HlmBadgeImports,
    HlmButtonImports,
    HlmCardImports,
    HlmIconImports,
    HlmSeparator,
    HlmMuted,
    HlmSmall,
  ],
  templateUrl: './studio-shell.html',
  styleUrl: './studio-shell.css',
})
export class StudioShell {
  protected readonly vm = inject(StudioShellViewModel);
}
