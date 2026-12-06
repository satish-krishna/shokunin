import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import { DEMO_STUDIO_TEMPLATES } from '../../demo/demo-templates';
import { clearLocalDraftsForTests } from '../core/draft-storage';
import { provideShokuninStudio } from '../core/host-context';
import { StatechartsViewModel } from './statecharts.view-model';

describe('StatechartsViewModel', () => {
  let vm: StatechartsViewModel;

  beforeEach(async () => {
    clearLocalDraftsForTests();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideShokuninStudio({
          backend: new DemoStudioBackend(),
          demoBackendFactory: () => new DemoStudioBackend(),
          templates: DEMO_STUDIO_TEMPLATES,
        }),
        StatechartsViewModel,
      ],
    });
    vm = TestBed.inject(StatechartsViewModel);
    await vm.loadCatalog();
  });

  it('loads demo statecharts in guided mode by default and syncs raw JSON text', () => {
    expect(vm.viewMode()).toBe('guided');
    expect(vm.catalog().length).toBeGreaterThanOrEqual(2);
    expect(vm.selectedId()).toBeTruthy();
    expect(vm.rawText()).toContain('"initial"');
    expect(vm.errorCount()).toBe(0);
  });

  it('creates an unpublished local draft, applies a blueprint, persists, and clears draft on publish', async () => {
    vm.startNewDraft();
    expect(vm.isNewDraft()).toBe(true);
    expect(vm.viewMode()).toBe('guided');
    expect(vm.localDrafts().length).toBe(1);

    vm.applyGuidedTemplate('expense-approval');
    expect(vm.definition().entityType).toBe('expense');
    expect(vm.localDrafts().some((d) => d.id === vm.selectedId())).toBe(true);

    const draftId = vm.selectedId();
    await vm.publishCurrent();
    expect(vm.isNewDraft()).toBe(false);
    expect(vm.localDrafts().some((d) => d.id === draftId)).toBe(false);
    expect(vm.catalog().some((c) => c.id === draftId)).toBe(true);
  });

  it('adds, renames, connects, reassigns, and deletes states/edges while keeping raw JSON in sync', () => {
    const before = Object.keys(vm.definition().states).length;
    vm.addState();
    expect(Object.keys(vm.definition().states).length).toBe(before + 1);

    vm.renameSelectedState('review_pending');
    expect(vm.selectedStateName()).toBe('review_pending');
    expect(vm.definition().states['review_pending']).toBeDefined();

    const initial = vm.definition().initial;
    vm.onCanvasConnect({ from: initial, to: 'review_pending' });
    expect(vm.rawText()).toContain('review_pending');

    // Rename target state and verify outgoing transition reference updates atomically
    vm.onSelectState('review_pending');
    vm.renameSelectedState('awaiting_signoff');
    const initTransitions = Object.values(vm.definition().states[initial].on).flat();
    expect(initTransitions.some((tr) => tr.to === 'awaiting_signoff')).toBe(true);

    // Reassign edge to a different state
    vm.addState();
    const secondTarget = vm.selectedStateName()!;
    vm.onCanvasReassign({
      previousFrom: initial,
      previousTo: 'awaiting_signoff',
      nextFrom: initial,
      nextTo: secondTarget,
    });
    const afterReassign = Object.values(vm.definition().states[initial].on).flat();
    expect(afterReassign.some((tr) => tr.to === secondTarget)).toBe(true);
    expect(afterReassign.some((tr) => tr.to === 'awaiting_signoff')).toBe(false);

    // Delete edge directly from canvas
    vm.onCanvasDeleteEdge({ from: initial, to: secondTarget });
    const afterDelete = Object.values(vm.definition().states[initial].on).flat();
    expect(afterDelete.some((tr) => tr.to === secondTarget)).toBe(false);
  });

  it('renames transition events, adds and reorders guarded branches, and wires deadline handlers', () => {
    const initial = vm.definition().initial;
    vm.onSelectState(initial);
    vm.addTransition();
    const addedEvent = vm.transitionEntries()[vm.transitionEntries().length - 1].event;

    vm.renameTransitionEvent(addedEvent, 'review.submitted');
    expect(vm.definition().states[initial].on['review.submitted']).toBeDefined();
    expect(vm.definition().states[initial].on[addedEvent]).toBeUndefined();

    vm.addTransitionBranch('review.submitted');
    vm.updateTransition('review.submitted', 0, 'when', 'priority == `1`');
    vm.updateTransition('review.submitted', 1, 'when', 'priority == `2`');
    vm.moveTransitionBranch('review.submitted', 1, -1);
    expect(vm.definition().states[initial].on['review.submitted'][0].when).toBe('priority == `2`');

    vm.toggleDeadline(true);
    expect(vm.deadlineNeedsHandler()).toBe(true);
    vm.wireDeadlineEvent();
    expect(vm.deadlineNeedsHandler()).toBe(false);
  });

  it('edits metadata, full dataSchema properties, and supports undo/redo', () => {
    const originalEntityType = vm.definition().entityType;
    vm.updateEntityType('release');
    vm.updateVersion('2');
    vm.updateMetadata('displayName', 'Release Lifecycle');
    vm.updateTags('deploy, prod');
    expect(vm.definition().entityType).toBe('release');
    expect(vm.definition().version).toBe(2);
    expect(vm.definition().metadata?.tags).toEqual(['deploy', 'prod']);

    vm.addSchemaField();
    const addedProp = vm.schemaProps()[vm.schemaProps().length - 1].name;
    vm.renameSchemaField(addedProp, 'severity');
    vm.updateSchemaFieldType('severity', 'string');
    vm.updateSchemaFieldEnum('severity', 'low, medium, high');
    vm.updateSchemaFieldDescription('severity', 'Incident severity');
    vm.toggleSchemaFieldRequired('severity', true);

    expect(vm.definition().dataSchema?.properties?.['severity']).toEqual({
      type: 'string',
      enum: ['low', 'medium', 'high'],
      description: 'Incident severity',
    });
    expect(vm.definition().dataSchema?.required).toContain('severity');

    expect(vm.canUndo()).toBe(true);
    vm.undo();
    expect(vm.definition().dataSchema?.required).not.toContain('severity');
    expect(vm.canRedo()).toBe(true);
    vm.redo();
    expect(vm.definition().dataSchema?.required).toContain('severity');

    while (vm.canUndo()) vm.undo();
    expect(vm.definition().entityType).toBe(originalEntityType);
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
