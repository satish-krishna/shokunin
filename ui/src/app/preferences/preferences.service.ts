import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { SHOKUNIN_HOST_CONTEXT } from '../core/host-context';

export type ThemeChoice = 'light' | 'dark' | 'system';

export interface Preferences {
  theme: ThemeChoice;
  compactTables: boolean;
}

const STORAGE_KEY = 'shokunin-studio.preferences';

const DEFAULTS: Preferences = {
  theme: 'system',
  compactTables: false,
};

@Injectable({ providedIn: 'root' })
export class PreferencesService {
  private readonly document = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);
  private readonly hostCtx = inject(SHOKUNIN_HOST_CONTEXT);
  private readonly view = this.document.defaultView;

  private readonly stored = signal<Preferences>(this.read());
  private readonly systemPrefersDark = signal(this.matchDark()?.matches ?? false);
  private readonly documentHasDarkClass = signal(
    this.document.documentElement?.classList?.contains('dark') ?? false,
  );

  readonly theme = computed(() => this.stored().theme);
  readonly compactTables = computed(() => this.stored().compactTables);

  readonly isDark = computed(() => {
    const hostDark = this.hostCtx.isDark;
    if (hostDark) {
      return hostDark();
    }
    if (this.hostCtx.mode() === 'embedded') {
      return this.documentHasDarkClass();
    }
    const choice = this.theme();
    return choice === 'dark' || (choice === 'system' && this.systemPrefersDark());
  });

  constructor() {
    const query = this.matchDark();
    if (query) {
      const onChange = (event: MediaQueryListEvent) => this.systemPrefersDark.set(event.matches);
      query.addEventListener('change', onChange);
      this.destroyRef.onDestroy(() => query.removeEventListener('change', onChange));
    }

    const root = this.document.documentElement;
    if (root && typeof MutationObserver !== 'undefined') {
      const observer = new MutationObserver(() => {
        this.documentHasDarkClass.set(root.classList.contains('dark'));
      });
      observer.observe(root, { attributes: true, attributeFilter: ['class'] });
      this.destroyRef.onDestroy(() => observer.disconnect());
    }
  }

  setTheme(theme: ThemeChoice): void {
    this.patch({ theme });
  }

  setCompactTables(compactTables: boolean): void {
    this.patch({ compactTables });
  }

  private patch(part: Partial<Preferences>): void {
    const next = { ...this.stored(), ...part };
    this.stored.set(next);
    this.write(next);
  }

  private matchDark(): MediaQueryList | null {
    const view = this.view;
    if (!view || typeof view.matchMedia !== 'function') return null;
    try {
      return view.matchMedia('(prefers-color-scheme: dark)');
    } catch {
      return null;
    }
  }

  private read(): Preferences {
    try {
      const raw = this.view?.localStorage.getItem(STORAGE_KEY);
      if (!raw) return { ...DEFAULTS };
      return { ...DEFAULTS, ...(JSON.parse(raw) as Partial<Preferences>) };
    } catch {
      return { ...DEFAULTS };
    }
  }

  private write(value: Preferences): void {
    try {
      this.view?.localStorage.setItem(STORAGE_KEY, JSON.stringify(value));
    } catch {
      // Storage unavailable.
    }
  }
}
