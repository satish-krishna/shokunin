import {
  InjectionToken,
  type EnvironmentProviders,
  type Signal,
  makeEnvironmentProviders,
  signal,
} from '@angular/core';
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import { type ShokuninScope } from './models';
import { HttpStudioBackend, type StudioBackend } from './studio-backend';
import { DEFAULT_STUDIO_TEMPLATES, type StudioTemplateCatalog } from './templates';

export type StudioNavItemId = 'entities' | 'runs' | 'statecharts' | 'workflows' | 'settings';

export interface StudioNavItem {
  readonly id: StudioNavItemId;
  readonly route: string;
  readonly label: string;
  readonly icon: string;
}

export interface StudioNavGroup {
  readonly id: string;
  readonly label?: string;
  readonly items: readonly StudioNavItemId[];
}

export interface ResolvedStudioNavGroup {
  readonly id: string;
  readonly label?: string;
  readonly items: readonly StudioNavItem[];
}

export const STUDIO_NAV_CATALOG: Readonly<Record<StudioNavItemId, StudioNavItem>> = {
  entities: { id: 'entities', route: 'entities', label: 'Entities', icon: 'lucideBoxes' },
  runs: { id: 'runs', route: 'runs', label: 'Runs', icon: 'lucidePlay' },
  statecharts: { id: 'statecharts', route: 'statecharts', label: 'Statecharts', icon: 'lucideGitBranch' },
  workflows: { id: 'workflows', route: 'workflows', label: 'Workflows', icon: 'lucideWorkflow' },
  settings: { id: 'settings', route: 'settings', label: 'Settings', icon: 'lucideSettings' },
};

/**
 * Default Studio navigation grouping:
 * - Runtime: Entities, Runs
 * - Authoring: Statecharts, Workflows
 * - System: Settings
 *
 * Hosts such as Dojo can override this order/grouping via `provideShokuninStudio({ navigation })`.
 */
export const DEFAULT_STUDIO_NAVIGATION: readonly StudioNavGroup[] = [
  { id: 'runtime', label: 'Runtime', items: ['entities', 'runs'] },
  { id: 'authoring', label: 'Authoring', items: ['statecharts', 'workflows'] },
  { id: 'system', items: ['settings'] },
];

export function resolveStudioNavGroups(groups: readonly StudioNavGroup[]): ResolvedStudioNavGroup[] {
  return groups
    .map((group) => ({
      id: group.id,
      label: group.label,
      items: group.items
        .map((id) => STUDIO_NAV_CATALOG[id])
        .filter((item): item is StudioNavItem => item !== undefined),
    }))
    .filter((group) => group.items.length > 0);
}

/**
 * Optional runtime boot config injected into index.html by `Shokunin.Studio.AspNetCore`
 * (`window.__SHOKUNIN_STUDIO_CONFIG__`) when hosted directly from an ASP.NET Core Shokunin host.
 */
export interface ShokuninStudioRuntimeConfig {
  apiBaseUrl?: string;
  hostLabel?: string;
  mode?: 'standalone' | 'embedded';
  basePath?: string;
  navigation?: readonly StudioNavGroup[];
}

export function readStudioRuntimeConfig(): ShokuninStudioRuntimeConfig | null {
  const g = globalThis as unknown as { __SHOKUNIN_STUDIO_CONFIG__?: ShokuninStudioRuntimeConfig };
  return g.__SHOKUNIN_STUDIO_CONFIG__ ?? null;
}

export interface StudioToast {
  id: string;
  level: 'info' | 'success' | 'warning' | 'error';
  title: string;
  detail?: string;
}

export interface ShokuninHostCallbacks {
  navigate?: (path: string) => void;
  notify?: (toast: StudioToast) => void;
  onEntitySelected?: (entityId: string, entityType: string) => void;
  onDefinitionPublished?: (id: string, version: number, kind: 'Statechart' | 'Workflow') => void;
  onRunLaunched?: (workflowId: string, instanceId: string) => void;
}

export interface ShokuninHostContext {
  /** 'standalone' renders the full sidebar + topbar shell; 'embedded' yields outer chrome to Dojo. */
  mode: Signal<'standalone' | 'embedded'>;
  /** Active Shokunin backend (HttpStudioBackend over @satish-krishna/shokunin-client or opt-in demo backend). */
  backend: Signal<StudioBackend>;
  /** Optional factory for an in-memory demo backend (omitted in bare-bones library builds). */
  demoBackendFactory?: (() => StudioBackend) | null;
  /** Route prefix owned by the host ('' in standalone, '/shokunin' in Dojo). */
  basePath: string;
  /** Effective token scopes for capability gating. */
  scopes: Signal<ReadonlySet<ShokuninScope>>;
  /** Ordered navigation groups displayed in the standalone sidebar and embedded StudioShell. */
  navigation: Signal<readonly StudioNavGroup[]>;
  /** Starter blueprints shown in Guided mode (defaults to bare-bones "Start Blank" only). */
  templates: Signal<StudioTemplateCatalog>;
  /** Optional reactive dark-theme signal owned by the host (e.g., Dojo) to sync Monaco with host branding. */
  isDark?: Signal<boolean> | null;
  /** Optional Dojo host callbacks for cross-module events and navigation. */
  host?: ShokuninHostCallbacks;
}

export const ALL_SHOKUNIN_SCOPES: ReadonlySet<ShokuninScope> = new Set<ShokuninScope>([
  'definitions:read',
  'definitions:publish',
  'entities:read',
  'entities:write',
  'commands:submit',
  'commands:read',
]);

function createDefaultBackend(demoBackendFactory?: (() => StudioBackend) | null): StudioBackend {
  const runtime = readStudioRuntimeConfig();
  if (runtime && typeof runtime.apiBaseUrl === 'string') {
    const cleanUrl = runtime.apiBaseUrl.trim().replace(/\/+$/, '');
    const client = createShokuninClient({ baseUrl: cleanUrl });
    return new HttpStudioBackend(client, runtime.hostLabel || cleanUrl || 'Shokunin Host');
  }
  if (demoBackendFactory) {
    return demoBackendFactory();
  }
  const client = createShokuninClient({ baseUrl: '' });
  return new HttpStudioBackend(client, runtime?.hostLabel || 'Shokunin Host');
}

export const SHOKUNIN_HOST_CONTEXT = new InjectionToken<ShokuninHostContext>('SHOKUNIN_HOST_CONTEXT', {
  providedIn: 'root',
  factory: () => {
    const runtime = readStudioRuntimeConfig();
    return {
      mode: signal<'standalone' | 'embedded'>(runtime?.mode ?? 'standalone'),
      backend: signal<StudioBackend>(createDefaultBackend()),
      demoBackendFactory: null,
      basePath: runtime?.basePath ?? '',
      scopes: signal<ReadonlySet<ShokuninScope>>(ALL_SHOKUNIN_SCOPES),
      navigation: signal<readonly StudioNavGroup[]>(runtime?.navigation ?? DEFAULT_STUDIO_NAVIGATION),
      templates: signal<StudioTemplateCatalog>(DEFAULT_STUDIO_TEMPLATES),
      isDark: null,
    };
  },
});

export interface ShokuninStudioConfig {
  mode?: 'standalone' | 'embedded' | Signal<'standalone' | 'embedded'>;
  backend?: StudioBackend | Signal<StudioBackend>;
  demoBackendFactory?: (() => StudioBackend) | null;
  basePath?: string;
  scopes?: ReadonlySet<ShokuninScope> | Signal<ReadonlySet<ShokuninScope>>;
  navigation?: readonly StudioNavGroup[] | Signal<readonly StudioNavGroup[]>;
  templates?: StudioTemplateCatalog | Signal<StudioTemplateCatalog>;
  isDark?: boolean | Signal<boolean>;
  host?: ShokuninHostCallbacks;
}

function asSignal<T>(value: T | Signal<T>): Signal<T> {
  return typeof value === 'function' ? (value as Signal<T>) : signal(value);
}

/**
 * Registers Shokunin Studio host configuration for Standalone, ASP.NET Core hosted, or Dojo embedded hosts.
 */
export function provideShokuninStudio(config: ShokuninStudioConfig = {}): EnvironmentProviders {
  const runtime = readStudioRuntimeConfig();
  const demoFactory = config.demoBackendFactory ?? null;
  const ctx: ShokuninHostContext = {
    mode: asSignal(config.mode ?? runtime?.mode ?? 'standalone'),
    backend: asSignal(config.backend ?? createDefaultBackend(demoFactory)),
    demoBackendFactory: demoFactory,
    basePath: config.basePath ?? runtime?.basePath ?? '',
    scopes: asSignal(config.scopes ?? ALL_SHOKUNIN_SCOPES),
    navigation: asSignal(config.navigation ?? runtime?.navigation ?? DEFAULT_STUDIO_NAVIGATION),
    templates: asSignal(config.templates ?? DEFAULT_STUDIO_TEMPLATES),
    isDark: config.isDark !== undefined ? asSignal(config.isDark) : null,
    host: config.host,
  };
  return makeEnvironmentProviders([{ provide: SHOKUNIN_HOST_CONTEXT, useValue: ctx }]);
}
