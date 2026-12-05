import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import { provideShokuninStudio } from '../core/host-context';
import { StudioService } from '../core/studio.service';
import { RunsViewModel } from './runs.view-model';

describe('RunsViewModel', () => {
  let vm: RunsViewModel;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideShokuninStudio({ backend: new DemoStudioBackend(), demoBackendFactory: () => new DemoStudioBackend() }),
        RunsViewModel,
      ],
    });
    const studio = TestBed.inject(StudioService);
    await studio.refreshDiscovery();
    vm = TestBed.inject(RunsViewModel);
    await vm.refresh();
  });

  it('loads demo workflow runs and command receipts', () => {
    expect(vm.runs().length).toBeGreaterThan(0);
    expect(vm.selectedRun()).toBeTruthy();
  });

  it('launches an ad-hoc workflow run and tracks it', async () => {
    const before = vm.runs().length;
    const wfId = vm.discoveryWorkflows()[0]?.id ?? 'wf.ai-review';
    vm.launchWorkflowId.set(wfId);
    await vm.launchWorkflowRun();
    expect(vm.runs().length).toBe(before + 1);
    expect(vm.selectedRun()?.workflowId).toBe(wfId);
  });
});
