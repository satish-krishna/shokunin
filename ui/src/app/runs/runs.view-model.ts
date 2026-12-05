import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import {
  type CommandReceiptModel,
  StudioService,
  type WorkflowRunModel,
} from '../core';
import { PreferencesService } from '../preferences/preferences.service';

@Injectable()
export class RunsViewModel {
  private readonly studio = inject(StudioService);
  private readonly prefs = inject(PreferencesService);
  private readonly router = inject(Router);

  readonly isDark = computed(() => this.prefs.isDark());
  readonly discoveryWorkflows = computed(() => this.studio.discoveryWorkflows());
  readonly isDemoMode = computed(() => this.studio.backend().mode === 'demo');

  readonly activeTab = signal<'workflows' | 'commands'>('workflows');
  readonly runs = signal<WorkflowRunModel[]>([]);
  readonly commands = signal<CommandReceiptModel[]>([]);
  readonly selectedRunId = signal<string | null>(null);
  readonly selectedCommandId = signal<string | null>(null);

  readonly lookupInstanceId = signal('');
  readonly lookupCommandId = signal('');
  readonly launchWorkflowId = signal('');

  readonly selectedRun = computed<WorkflowRunModel | null>(() => {
    const id = this.selectedRunId();
    return this.runs().find((r) => r.instanceId === id) ?? this.runs()[0] ?? null;
  });

  readonly selectedCommand = computed<CommandReceiptModel | null>(() => {
    const id = this.selectedCommandId();
    return this.commands().find((c) => c.commandId === id) ?? this.commands()[0] ?? null;
  });

  readonly selectedRunEmittedEvents = computed(() => {
    const wfId = this.selectedRun()?.workflowId;
    if (!wfId) return [];
    return this.discoveryWorkflows().find((w) => w.id === wfId)?.emittedEvents ?? [];
  });

  readonly selectedRunDataJson = computed(() =>
    JSON.stringify(this.selectedRun()?.data ?? {}, null, 2),
  );

  readonly selectedCommandJson = computed(() =>
    JSON.stringify(this.selectedCommand() ?? {}, null, 2),
  );

  constructor() {
    effect(() => {
      const _backend = this.studio.backend();
      void this.refresh();
    });

    effect(() => {
      const wfs = this.discoveryWorkflows();
      if (wfs.length > 0 && !this.launchWorkflowId()) {
        this.launchWorkflowId.set(wfs[0].id);
      }
    });

    effect(() => {
      const focusId = this.studio.focusRunId();
      if (focusId) {
        this.studio.focusRunId.set(null);
        this.activeTab.set('workflows');
        this.selectedRunId.set(focusId);
        void this.refresh();
      }
    });
  }

  async refresh(): Promise<void> {
    try {
      const backend = this.studio.backend();
      const [runs, commands] = await Promise.all([
        backend.listTrackedRuns(),
        backend.listTrackedCommands(),
      ]);
      this.runs.set(runs);
      this.commands.set(commands);
      if (!this.selectedRunId() && runs[0]) this.selectedRunId.set(runs[0].instanceId);
      if (!this.selectedCommandId() && commands[0]) this.selectedCommandId.set(commands[0].commandId);
    } catch (err) {
      this.studio.notify('error', 'Failed to refresh runs', err instanceof Error ? err.message : String(err));
    }
  }

  async lookupInstance(): Promise<void> {
    const id = this.lookupInstanceId().trim();
    if (!id) return;
    try {
      const run = await this.studio.backend().getInstanceStatus(id);
      this.lookupInstanceId.set('');
      await this.refresh();
      this.selectedRunId.set(run.instanceId);
      this.studio.notify('success', `Loaded instance ${run.instanceId}`, `Status: ${run.status}`);
    } catch (err) {
      this.studio.notify('error', `Instance "${id}" lookup failed`, err instanceof Error ? err.message : String(err));
    }
  }

  async lookupCommand(): Promise<void> {
    const id = this.lookupCommandId().trim();
    if (!id) return;
    try {
      const cmd = await this.studio.backend().getCommand(id);
      this.lookupCommandId.set('');
      await this.refresh();
      this.selectedCommandId.set(cmd.commandId);
      this.studio.notify('success', `Loaded receipt ${cmd.commandId}`, `Status: ${cmd.status}`);
    } catch (err) {
      this.studio.notify('error', `Command "${id}" lookup failed`, err instanceof Error ? err.message : String(err));
    }
  }

  async launchWorkflowRun(): Promise<void> {
    const wfId = this.launchWorkflowId();
    const backend = this.studio.backend();
    if (!wfId || !backend.launchDemoRun) {
      this.studio.notify('info', 'Standalone launch endpoint pending', 'Connect Demo Store or add POST /v1/workflows/{id}/runs.');
      return;
    }
    const run = await backend.launchDemoRun(wfId);
    await this.refresh();
    this.selectedRunId.set(run.instanceId);
    this.studio.notify('success', `Launched ${wfId}`, `Instance ${run.instanceId} is Runnable.`);
  }

  async completeRun(emittedEvent: string | null, status: 'Complete' | 'Terminated'): Promise<void> {
    const run = this.selectedRun();
    const backend = this.studio.backend();
    if (!run || !backend.completeDemoRun) return;
    await backend.completeDemoRun(run.instanceId, emittedEvent, status);
    await this.refresh();
    this.studio.notify(
      status === 'Complete' ? 'success' : 'warning',
      `Run ${run.instanceId} → ${status}`,
      emittedEvent && run.parentEntityId
        ? `Routed "${emittedEvent}" back to entity ${run.parentEntityId}.`
        : undefined,
    );
  }

  openEntity(entityId: string): void {
    this.studio.focusEntityId.set(entityId);
    const target = this.studio.basePath ? `${this.studio.basePath}/entities` : '/entities';
    if (this.studio.hostCallbacks?.navigate) this.studio.hostCallbacks.navigate(target);
    else void this.router.navigate([target]);
  }

  openWorkflow(workflowId: string): void {
    this.studio.focusWorkflowId.set(workflowId);
    const target = this.studio.basePath ? `${this.studio.basePath}/workflows` : '/workflows';
    if (this.studio.hostCallbacks?.navigate) this.studio.hostCallbacks.navigate(target);
    else void this.router.navigate([target]);
  }
}
