import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { EntitiesViewModel } from './entities.view-model';

describe('EntitiesViewModel', () => {
  let vm: EntitiesViewModel;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideRouter([]), EntitiesViewModel],
    });
    vm = TestBed.inject(EntitiesViewModel);
    await vm.loadAll();
  });

  it('loads demo entities and resolves pinned statechart overlay', () => {
    expect(vm.entities().length).toBeGreaterThanOrEqual(3);
    expect(vm.selectedEntity()).toBeTruthy();
    expect(vm.pinnedStatechart()).toBeTruthy();
  });

  it('creates a new entity and dispatches a command', async () => {
    const defId = vm.statechartDefs()[0].id;
    await vm.createEntity({
      id: 'ent-test-01',
      definitionId: defId,
      dataJson: '{"title":"Spec test","riskTier":"low","approvals":2}',
    });
    expect(vm.selectedEntity()?.id).toBe('ent-test-01');
    const suggested = vm.suggestedEvents();
    expect(suggested.length).toBeGreaterThan(0);
    await vm.submitCommand({
      commandId: 'cmd-test-01',
      event: suggested[0],
      payloadJson: '{}',
    });
    expect(vm.transitions().length).toBeGreaterThan(0);
  });
});
