import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import { provideShokuninStudio } from '../core/host-context';
import { StatechartsViewModel } from './statecharts.view-model';

describe('StatechartsViewModel', () => {
  let vm: StatechartsViewModel;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideShokuninStudio({ backend: new DemoStudioBackend(), demoBackendFactory: () => new DemoStudioBackend() }),
        StatechartsViewModel,
      ],
    });
    vm = TestBed.inject(StatechartsViewModel);
    await vm.loadCatalog();
  });

  it('loads demo statecharts and syncs raw JSON text', () => {
    expect(vm.catalog().length).toBeGreaterThanOrEqual(2);
    expect(vm.selectedId()).toBeTruthy();
    expect(vm.rawText()).toContain('"initial"');
    expect(vm.errorCount()).toBe(0);
  });

  it('adds a state, connects a Foblex edge, and keeps raw JSON in sync', () => {
    const before = Object.keys(vm.definition().states).length;
    vm.addState();
    const after = Object.keys(vm.definition().states).length;
    expect(after).toBe(before + 1);

    const addedName = vm.selectedStateName()!;
    const initial = vm.definition().initial;
    vm.onCanvasConnect({ from: initial, to: addedName });
    expect(vm.rawText()).toContain(addedName);
  });

  it('publishes an immutable new version when valid', async () => {
    const startVersion = vm.currentVersion();
    vm.addState();
    const addedName = vm.selectedStateName()!;
    vm.onCanvasConnect({ from: vm.definition().initial, to: addedName });
    await vm.publishCurrent();
    expect(vm.currentVersion()).toBe(startVersion + 1);
  });
});
