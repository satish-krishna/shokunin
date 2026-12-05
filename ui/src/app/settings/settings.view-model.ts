import { Injectable, computed, inject } from '@angular/core';
import { StudioService } from '../core/studio.service';
import type { ConnectionModel } from '../core/studio.schemas';
import { PreferencesService, type ThemeChoice } from '../preferences/preferences.service';

export type HostModeChoice = 'standalone' | 'embedded';

@Injectable()
export class SettingsViewModel {
  private readonly preferences = inject(PreferencesService);
  private readonly studio = inject(StudioService);

  readonly theme = computed(() => this.preferences.theme());
  readonly compactTables = computed(() => this.preferences.compactTables());
  readonly hostMode = computed(() => this.studio.hostMode());

  readonly backendLabel = computed(() => this.studio.backend().label);
  readonly backendKind = computed(() => this.studio.backend().mode);
  readonly hasDemoBackend = computed(() => this.studio.hasDemoBackend());
  readonly discoveryStepCount = computed(() => this.studio.discoverySteps().length);
  readonly discoveryWorkflowCount = computed(() => this.studio.discoveryWorkflows().length);

  readonly connectionInitial = computed<ConnectionModel>(() => ({
    baseUrl: this.studio.liveBaseUrl(),
    token: this.studio.liveToken(),
  }));

  readonly themeOptions: ReadonlyArray<{ value: ThemeChoice; label: string }> = [
    { value: 'light', label: 'Light' },
    { value: 'dark', label: 'Dark' },
    { value: 'system', label: 'Follow system' },
  ];

  readonly hostModeOptions: ReadonlyArray<{ value: HostModeChoice; label: string }> = [
    { value: 'standalone', label: 'Standalone Studio (Full Sidebar + Topbar)' },
    { value: 'embedded', label: 'Dojo Module Preview (Compact Module Strip)' },
  ];

  setTheme(theme: ThemeChoice): void {
    this.preferences.setTheme(theme);
  }

  setCompactTables(compact: boolean): void {
    this.preferences.setCompactTables(compact);
  }

  setHostMode(mode: HostModeChoice): void {
    this.studio.setHostModePreview(mode);
  }

  connectLive(model: ConnectionModel): void {
    this.studio.connectLive(model.baseUrl, model.token);
  }

  useDemo(): void {
    this.studio.connectDemo();
  }

  refreshDiscovery(): void {
    void this.studio.refreshDiscovery();
  }
}
