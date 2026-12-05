import {
  InjectionToken,
  type EnvironmentProviders,
  type Signal,
  makeEnvironmentProviders,
  signal,
} from '@angular/core';
import { type ShokuninScope } from './models';
import { DemoStudioBackend, type StudioBackend } from './studio-backend';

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
  /** Active Shokunin backend (HttpStudioBackend over @satish-krishna/shokunin-client or DemoStudioBackend). */
  backend: Signal<StudioBackend>;
  /** Route prefix owned by the host ('' in standalone, '/dojo/shokunin' in Dojo). */
  basePath: string;
  /** Effective token scopes for capability gating. */
  scopes: Signal<ReadonlySet<ShokuninScope>>;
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

export const SHOKUNIN_HOST_CONTEXT = new InjectionToken<ShokuninHostContext>('SHOKUNIN_HOST_CONTEXT', {
  providedIn: 'root',
  factory: () => ({
    mode: signal<'standalone' | 'embedded'>('standalone'),
    backend: signal<StudioBackend>(new DemoStudioBackend()),
    basePath: '',
    scopes: signal<ReadonlySet<ShokuninScope>>(ALL_SHOKUNIN_SCOPES),
  }),
});

export interface ShokuninStudioConfig {
  mode?: 'standalone' | 'embedded' | Signal<'standalone' | 'embedded'>;
  backend?: StudioBackend | Signal<StudioBackend>;
  basePath?: string;
  scopes?: ReadonlySet<ShokuninScope> | Signal<ReadonlySet<ShokuninScope>>;
  host?: ShokuninHostCallbacks;
}

function asSignal<T>(value: T | Signal<T>): Signal<T> {
  return typeof value === 'function' ? (value as Signal<T>) : signal(value);
}

/**
 * Registers Shokunin Studio host configuration for either Standalone or Dojo embedded hosts.
 */
export function provideShokuninStudio(config: ShokuninStudioConfig = {}): EnvironmentProviders {
  const ctx: ShokuninHostContext = {
    mode: asSignal(config.mode ?? 'standalone'),
    backend: asSignal(config.backend ?? new DemoStudioBackend()),
    basePath: config.basePath ?? '',
    scopes: asSignal(config.scopes ?? ALL_SHOKUNIN_SCOPES),
    host: config.host,
  };
  return makeEnvironmentProviders([{ provide: SHOKUNIN_HOST_CONTEXT, useValue: ctx }]);
}
