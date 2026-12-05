import { DOCUMENT } from '@angular/common';
import { Injectable, computed, effect, inject } from '@angular/core';
import { resolveStudioNavGroups } from './core/host-context';
import { StudioService } from './core/studio.service';
import { PreferencesService } from './preferences/preferences.service';

@Injectable()
export class AppShellViewModel {
  private readonly document = inject(DOCUMENT);
  private readonly preferences = inject(PreferencesService);
  private readonly studio = inject(StudioService);

  readonly isDark = computed(() => this.preferences.isDark());
  readonly hostMode = computed(() => this.studio.hostMode());
  readonly backendLabel = computed(() => this.studio.backend().label);
  readonly backendKind = computed(() => this.studio.backend().mode);
  readonly navGroups = computed(() => resolveStudioNavGroups(this.studio.navigation()));
  readonly toasts = computed(() => this.studio.toasts());

  constructor() {
    effect(() => {
      this.document.documentElement.classList.toggle('dark', this.isDark());
    });
  }

  toggleTheme(): void {
    this.preferences.setTheme(this.preferences.isDark() ? 'light' : 'dark');
  }

  toggleHostMode(): void {
    this.studio.setHostModePreview(this.hostMode() === 'standalone' ? 'embedded' : 'standalone');
  }

  dismissToast(id: string): void {
    this.studio.dismissToast(id);
  }
}
