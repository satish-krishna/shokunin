import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import { DEMO_STUDIO_TEMPLATES } from '../../demo/demo-templates';
import { clearLocalDraftsForTests } from '../core/draft-storage';
import { provideShokuninStudio } from '../core/host-context';
import { StudioService } from '../core/studio.service';
import { WorkflowsViewModel } from './workflows.view-model';

describe('WorkflowsViewModel', () => {
  let vm: WorkflowsViewModel;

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
        WorkflowsViewModel,
      ],
    });
    const studio = TestBed.inject(StudioService);
    await studio.refreshDiscovery();
    vm = TestBed.inject(WorkflowsViewModel);
    await vm.loadCatalog();
  });

  it('loads demo workflows in guided mode by default and validates cleanly', () => {
    expect(vm.viewMode()).toBe('guided');
    expect(vm.catalog().length).toBeGreaterThanOrEqual(2);
    expect(vm.selectedId()).toBeTruthy();
    expect(vm.definition().steps.length).toBeGreaterThan(0);
    expect(vm.errorCount()).toBe(0);
  });

  it('creates an unpublished workflow draft, applies a blueprint, and clears draft on publish', async () => {
    vm.startNewDraft();
    expect(vm.isNewDraft()).toBe(true);
    expect(vm.localDrafts().length).toBe(1);

    vm.applyGuidedTemplate('http-notify-pipeline');
    const draftId = vm.selectedId();
    expect(vm.definition().steps.length).toBe(2);

    await vm.publishCurrent();
    expect(vm.isNewDraft()).toBe(false);
    expect(vm.localDrafts().some((d) => d.id === draftId)).toBe(false);
    expect(vm.catalog().some((c) => c.id === draftId)).toBe(true);
  });

  it('adds, renames, reorders, connects, reassigns, and disconnects steps via Foblex ports', () => {
    const beforeCount = vm.definition().steps.length;
    vm.appendStep('http-call');
    expect(vm.definition().steps.length).toBe(beforeCount + 1);

    const addedId = vm.selectedStepId()!;
    const firstId = vm.definition().steps[0].id;
    vm.onStepConnected({ sourceId: firstId, outcomeKey: null, targetId: addedId });

    // Rename target step and verify source's `next` reference updates atomically
    vm.onSelectStep(addedId);
    vm.renameSelectedStep('call_gateway');
    expect(vm.selectedStepId()).toBe('call_gateway');
    expect(vm.definition().steps.find((s) => s.id === firstId)?.next).toBe('call_gateway');

    // Reassign edge to another step, then disconnect
    vm.appendStep('delay');
    const delayId = vm.selectedStepId()!;
    vm.onEdgeReassigned({
      previousSourceId: firstId,
      previousOutcomeKey: null,
      previousTargetId: 'call_gateway',
      nextSourceId: firstId,
      nextOutcomeKey: null,
      nextTargetId: delayId,
    });
    expect(vm.definition().steps.find((s) => s.id === firstId)?.next).toBe(delayId);

    vm.onEdgeDeleted({ sourceId: firstId, outcomeKey: null, targetId: delayId });
    expect(vm.definition().steps.find((s) => s.id === firstId)?.next).toBeUndefined();

    // Entry step promotion
    vm.onSelectStep('call_gateway');
    vm.setSelectedStepAsEntry();
    expect(vm.definition().steps[0].id).toBe('call_gateway');
  });

  it('edits branching outcomes, default target, and full onError policy', () => {
    vm.appendStep('run-ci-suite');
    const ciId = vm.selectedStepId()!;
    vm.setRoutingMode('branch');
    expect(vm.selectedStepIsBranch()).toBe(true);

    vm.addOutcomeEntry();
    const lastKey = vm.selectedOutcomeEntries()[vm.selectedOutcomeEntries().length - 1].key;
    vm.renameOutcomeKey(lastKey, 'skipped');
    expect(vm.selectedStep()?.outcomes?.['skipped']).toBeDefined();

    const fallback = vm.otherStepIds()[0];
    vm.updateStepField('default', fallback);
    expect(vm.selectedStep()?.default).toBe(fallback);

    vm.removeOutcomeEntry('skipped');
    expect(vm.selectedStep()?.outcomes?.['skipped']).toBeUndefined();

    // Full onError configuration
    vm.toggleOnError(true);
    vm.updateOnErrorBehavior('retry');
    vm.updateOnErrorField('retryInterval', '00:01:00');
    vm.updateOnErrorMaxRetries('5');
    vm.updateOnErrorField('onExhausted', 'compensate');
    vm.updateOnErrorField('compensateWith', fallback);
    expect(vm.selectedStep()?.onError).toEqual({
      behavior: 'retry',
      retryInterval: '00:01:00',
      maxRetries: 5,
      onExhausted: 'compensate',
      compensateWith: fallback,
    });

    // Undo / redo
    expect(vm.canUndo()).toBe(true);
    vm.undo();
    expect(vm.selectedStep()?.onError?.compensateWith).toBeUndefined();
    expect(vm.canRedo()).toBe(true);
    vm.redo();
    expect(vm.definition().steps.find((s) => s.id === ciId)?.onError?.compensateWith).toBe(fallback);
  });

  it('authors container bodies (do & parallel branches), built-in shapes, and workflow metadata', () => {
    // foreach container + nested child step editing
    vm.appendStep('foreach');
    const loopId = vm.selectedStepId()!;
    vm.updateStepField('foreach', '$.orders');
    vm.toggleRunParallel(true);
    vm.addBodyStep();
    expect(vm.isSelectedChildStep()).toBe(true);

    const childId = vm.selectedStepId()!;
    vm.renameSelectedStep('notify_owner');
    vm.updateStepField('inputPath', '$.owner');
    expect(vm.definition().steps.find((s) => s.id === loopId)?.do?.some((c) => c.id === 'notify_owner')).toBe(true);
    expect(vm.selectedStepId()).not.toBe(childId);

    vm.selectParentStep();
    expect(vm.selectedStepId()).toBe(loopId);
    vm.deleteStepById('notify_owner');
    expect(vm.definition().steps.find((s) => s.id === loopId)?.do?.some((c) => c.id === 'notify_owner')).toBe(false);

    // parallel container branches
    vm.appendStep('parallel');
    const parId = vm.selectedStepId()!;
    vm.addParallelBranch();
    expect(vm.definition().steps.find((s) => s.id === parId)?.branches?.length).toBe(2);
    vm.removeParallelBranch(1);
    expect(vm.definition().steps.find((s) => s.id === parId)?.branches?.length).toBe(1);

    // recur + waitFor + publishEvent built-in fields
    vm.appendStep('recur');
    vm.updateRecurField('every', '00:02:00');
    vm.updateRecurField('until', '$.complete');
    expect(vm.selectedStep()?.recur).toEqual({ every: '00:02:00', until: '$.complete' });

    vm.appendStep('waitFor');
    vm.updateWaitForField('event', 'approval.received');
    vm.updateWaitForField('key', '$.ticketId');
    expect(vm.selectedStep()?.waitFor).toEqual({ event: 'approval.received', key: '$.ticketId' });

    vm.appendStep('publishEvent');
    vm.updatePublishEventField('event', 'build.done');
    vm.updatePublishEventField('key', '$.runId');
    vm.updatePublishEventField('payload', '$.summary');
    expect(vm.selectedStep()?.publishEvent).toEqual({ event: 'build.done', key: '$.runId', payload: '$.summary' });

    // Metadata, tags, emittedEvents, and JSON schemas
    vm.updateWorkflowId('order-fulfillment');
    vm.updateWorkflowVersion('3');
    vm.updateTags('orders, fulfillment');
    vm.addEmittedEvent();
    const evIdx = (vm.definition().metadata.emittedEvents?.length ?? 1) - 1;
    vm.updateEmittedEvent(evIdx, 'event', 'activity.fulfilled');
    vm.updateEmittedEvent(evIdx, 'description', 'Emitted when order completes');
    vm.updateWorkflowSchema('inputSchema', '{ "type": "object" }');
    expect(vm.schemaEditError()).toBeNull();
    expect(vm.definition().id).toBe('order-fulfillment');
    expect(vm.definition().version).toBe(3);
    expect(vm.definition().metadata.tags).toEqual(['orders', 'fulfillment']);
    expect(vm.definition().metadata.inputSchema).toEqual({ type: 'object' });
  });

  it('surfaces Discovery schemas for schemaSteps and gates inputPath/outputPath for raw customSteps', () => {
    vm.appendStep('http-call');
    expect(vm.selectedStepShowsInputPath()).toBe(true);
    expect(vm.selectedStepShowsOutputPath()).toBe(true);
    expect(vm.selectedStepInputFields().map((f) => f.name)).toContain('url');
    expect(vm.selectedStepOutputFields().map((f) => f.name)).toContain('statusCode');

    vm.appendStep('audit-checkpoint');
    expect(vm.selectedStep()?.inputPath).toBeUndefined();
    expect(vm.selectedStep()?.outputPath).toBeUndefined();
    expect(vm.selectedStepShowsInputPath()).toBe(false);
    expect(vm.selectedStepShowsOutputPath()).toBe(false);
    expect(vm.selectedStepSupportsBranching()).toBe(false);
    expect(vm.selectedStepSupportsOnError()).toBe(true);
    expect(vm.errorCount()).toBe(0);
  });
});
