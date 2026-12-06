import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { createShokuninClient } from '@satish-krishna/shokunin-client';
import { SkMonacoLoader } from '@shokunin/ui/monaco';
import { SHOKUNIN_HOST_CONTEXT, readStudioRuntimeConfig, type StudioToast } from './host-context';
import type {
  DiscoveryCapabilitiesModel,
  DiscoveryStepModel,
  DiscoveryWorkflowModel,
  ShokuninScope,
} from './models';
import {
  STATECHART_SCHEMA_URI,
  WORKFLOW_SCHEMA_URI,
  buildStatechartJsonSchema,
  buildWorkflowJsonSchema,
} from './schemas';
import { HttpStudioBackend, type StudioBackend } from './studio-backend';
import { resolveStatechartTemplates, resolveWorkflowTemplates } from './templates';

@Injectable({ providedIn: 'root' })
export class StudioService {
  private readonly hostCtx = inject(SHOKUNIN_HOST_CONTEXT);
  private readonly monacoLoader = inject(SkMonacoLoader);

  private readonly overrideBackend = signal<StudioBackend | null>(null);
  private readonly overrideMode = signal<'standalone' | 'embedded' | null>(null);

  readonly backend = computed<StudioBackend>(() => this.overrideBackend() ?? this.hostCtx.backend());
  readonly hasDemoBackend = computed(() => typeof this.hostCtx.demoBackendFactory === 'function');
  readonly hostMode = computed<'standalone' | 'embedded'>(() => this.overrideMode() ?? this.hostCtx.mode());
  readonly navigation = this.hostCtx.navigation;
  readonly basePath = this.hostCtx.basePath;
  readonly hostCallbacks = this.hostCtx.host;
  readonly statechartTemplates = computed(() => resolveStatechartTemplates(this.hostCtx.templates()));
  readonly workflowTemplates = computed(() => resolveWorkflowTemplates(this.hostCtx.templates()));
  readonly draftNamespace = computed(() => {
    const active = this.backend();
    const liveUrl = this.liveBaseUrl().trim();
    return active.mode === 'live' && liveUrl ? `live:${liveUrl}` : `${active.mode}:${active.label}`;
  });

  readonly liveBaseUrl = signal(readStudioRuntimeConfig()?.apiBaseUrl ?? '');
  readonly liveToken = signal('');

  readonly capabilities = signal<DiscoveryCapabilitiesModel>({
    expressionLanguages: { default: 'jsonpath', supported: ['jsonpath', 'jmespath'] },
    statechart: {
      guardLanguage: 'jmespath',
      reservedEventPrefix: 'activity.',
      systemEvents: [
        { event: 'activity.failed', description: 'Emitted when a state activity workflow faults.' },
        { event: 'activity.settled', description: 'Emitted when a state activity finishes without an explicit event.' },
        { event: 'child.changed', description: 'Emitted to a parent entity when a direct child is created or commits a state/status change.' },
      ],
    },
  });

  readonly discoverySteps = signal<DiscoveryStepModel[]>([]);
  readonly discoveryWorkflows = signal<DiscoveryWorkflowModel[]>([]);
  readonly toasts = signal<StudioToast[]>([]);

  readonly focusWorkflowId = signal<string | null>(null);
  readonly focusEntityId = signal<string | null>(null);
  readonly focusRunId = signal<string | null>(null);

  constructor() {
    effect(() => {
      const _active = this.backend();
      void this.refreshDiscovery();
    });
  }

  hasScope(scope: ShokuninScope): boolean {
    return this.hostCtx.scopes().has(scope);
  }

  setHostModePreview(mode: 'standalone' | 'embedded'): void {
    this.overrideMode.set(mode);
  }

  connectDemo(): void {
    const factory = this.hostCtx.demoBackendFactory;
    if (!factory) {
      return;
    }
    this.overrideBackend.set(factory());
    this.notify('info', 'Connected to Interactive Demo Store', 'Using opt-in in-memory Shokunin simulator.');
  }

  connectLive(baseUrl: string, token: string): void {
    const cleanUrl = baseUrl.trim().replace(/\/+$/, '');
    this.liveBaseUrl.set(cleanUrl);
    this.liveToken.set(token.trim());
    const client = createShokuninClient({
      baseUrl: cleanUrl,
      getAccessToken: () => this.liveToken() || undefined,
    });
    this.overrideBackend.set(new HttpStudioBackend(client, cleanUrl));
    this.notify('success', 'Connected to Shokunin Host', cleanUrl);
  }

  notify(level: StudioToast['level'], title: string, detail?: string): void {
    const toast: StudioToast = {
      id: Math.random().toString(16).slice(2, 10),
      level,
      title,
      detail,
    };
    this.hostCtx.host?.notify?.(toast);
    this.toasts.update((list) => [...list.slice(-3), toast]);
    setTimeout(() => {
      this.toasts.update((list) => list.filter((t) => t.id !== toast.id));
    }, 4200);
  }

  dismissToast(id: string): void {
    this.toasts.update((list) => list.filter((t) => t.id !== id));
  }

  async refreshDiscovery(): Promise<void> {
    const backend = this.backend();
    try {
      const [caps, steps, workflows] = await Promise.all([
        backend.getCapabilities(),
        backend.listDiscoverySteps(),
        backend.listDiscoveryWorkflows(),
      ]);
      this.capabilities.set(caps);
      this.discoverySteps.set(steps);
      this.discoveryWorkflows.set(workflows);

      await this.monacoLoader.configureSchemas([
        {
          uri: STATECHART_SCHEMA_URI,
          fileMatch: ['*statechart*.json'],
          schema: buildStatechartJsonSchema(workflows, caps),
        },
        {
          uri: WORKFLOW_SCHEMA_URI,
          fileMatch: ['*workflow*.json'],
          schema: buildWorkflowJsonSchema(steps, caps),
        },
      ]);
    } catch (err) {
      this.notify(
        'warning',
        'Discovery bootstrap issue',
        err instanceof Error ? err.message : 'Unable to reach /v1/discovery/* endpoints.',
      );
    }
  }
}
