import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import { provideShokuninStudio } from '../core/host-context';
import { EntitiesViewModel } from './entities.view-model';

describe('EntitiesViewModel', () => {
  let vm: EntitiesViewModel;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideShokuninStudio({ backend: new DemoStudioBackend(), demoBackendFactory: () => new DemoStudioBackend() }),
        EntitiesViewModel,
      ],
    });
    vm = TestBed.inject(EntitiesViewModel);
    await vm.loadAll();
  });

  it('loads demo hierarchy entities, resolves pinned statechart overlay, and summarizes children', () => {
    expect(vm.entities().length).toBeGreaterThanOrEqual(6);
    expect(vm.selectedEntity()?.id).toBe('app-core');
    expect(vm.pinnedStatechart()).toBeTruthy();
    expect(vm.selectedChildSummary()?.total).toBe(2);
    expect(vm.selectedChildren().map((c) => c.id)).toEqual(['mod-auth', 'mod-billing']);
  });

  it('creates a child feature under a module and dispatches a command that updates parent state', async () => {
    await vm.createEntity({
      id: 'feat-test-01',
      definitionId: 'feature',
      parentId: 'mod-billing',
      dataJson: '{"title":"Spec test","branch":"feat/spec","expedite":false}',
    });
    expect(vm.selectedEntity()?.id).toBe('feat-test-01');
    expect(vm.selectedEntity()?.parentId).toBe('mod-billing');
    const suggested = vm.suggestedEvents();
    expect(suggested).toContain('build.start');
    await vm.submitCommand({
      commandId: 'cmd-test-01',
      event: suggested[0],
      payloadJson: '{}',
    });
    expect(vm.transitions().length).toBeGreaterThan(0);
    expect(vm.entities().find((e) => e.id === 'mod-billing')?.state).toBe('building');
  });

  it('loads the selected definition dataSchema and initial state for schema-driven creation', async () => {
    await vm.selectCreateDefinition('feature');
    expect(vm.createInitialState()).toBeTruthy();
    expect(vm.createSchema()?.properties?.['title']).toBeDefined();
  });
});
