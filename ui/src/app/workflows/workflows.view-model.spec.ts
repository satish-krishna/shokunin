import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import { provideShokuninStudio } from '../core/host-context';
import { WorkflowsViewModel } from './workflows.view-model';

describe('WorkflowsViewModel', () => {
  let vm: WorkflowsViewModel;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideShokuninStudio({ backend: new DemoStudioBackend(), demoBackendFactory: () => new DemoStudioBackend() }),
        WorkflowsViewModel,
      ],
    });
    vm = TestBed.inject(WorkflowsViewModel);
    await vm.loadCatalog();
  });

  it('loads demo workflows and validates cleanly', () => {
    expect(vm.catalog().length).toBeGreaterThanOrEqual(2);
    expect(vm.selectedId()).toBeTruthy();
    expect(vm.definition().steps.length).toBeGreaterThan(0);
    expect(vm.errorCount()).toBe(0);
  });

  it('adds a built-in step and connects via Foblex port', () => {
    const beforeCount = vm.definition().steps.length;
    vm.appendStep('log');
    expect(vm.definition().steps.length).toBe(beforeCount + 1);
    const addedId = vm.selectedStepId()!;
    const firstId = vm.definition().steps[0].id;
    vm.onStepConnected({ sourceId: firstId, outcomeKey: null, targetId: addedId });
    expect(vm.rawText()).toContain(addedId);
  });
});
