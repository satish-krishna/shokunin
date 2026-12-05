import { Component, inject } from '@angular/core';
import { HlmBadgeImports } from '@spartan-ng/helm/badge';
import { HlmButtonImports } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmLabelImports } from '@spartan-ng/helm/label';
import { HlmSelectImports } from '@spartan-ng/helm/select';
import { HlmSwitchImports } from '@spartan-ng/helm/switch';
import { HlmH1, HlmMuted } from '@spartan-ng/helm/typography';
import { ConnectionForm } from '../ui/connection-form/connection-form';
import { SettingsViewModel } from './settings.view-model';

@Component({
  selector: 'app-settings',
  providers: [SettingsViewModel],
  imports: [
    HlmBadgeImports,
    HlmButtonImports,
    HlmCardImports,
    HlmLabelImports,
    HlmSelectImports,
    HlmSwitchImports,
    HlmH1,
    HlmMuted,
    ConnectionForm,
  ],
  templateUrl: './settings.html',
  styleUrl: './settings.css',
})
export class Settings {
  protected readonly vm = inject(SettingsViewModel);

  protected readonly themeToString = (value: string) =>
    this.vm.themeOptions.find((option) => option.value === value)?.label ?? '';

  protected readonly hostModeToString = (value: string) =>
    this.vm.hostModeOptions.find((option) => option.value === value)?.label ?? '';
}
