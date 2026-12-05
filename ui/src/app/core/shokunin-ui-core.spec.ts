import { describe, expect, it } from 'vitest';
import {
  DemoStudioBackend,
  buildStatechartJsonSchema,
  buildWorkflowJsonSchema,
  evaluateJmesGuard,
  layoutStatechartGraph,
  layoutWorkflowGraph,
  simulateStatechartEvent,
  validateResourceId,
  validateStatechart,
  validateWorkflow,
  type StatechartDefinitionModel,
  type WorkflowDefinitionModel,
} from './index';

describe('shokunin-ui-core engine-parity validators', () => {
  it('enforces C22 (initial state cannot run activity), C17 (guard field in schema), and C32 (unhandled deadline)', () => {
    const def: StatechartDefinitionModel = {
      entityType: 'feature',
      version: 1,
      dataSchema: {
        type: 'object',
        properties: { riskTier: { type: 'string' } },
      },
      initial: 'draft',
      states: {
        draft: {
          activity: 'run-ci-pipeline',
          deadline: { after: 'PT1H', emit: 'draft.expired' },
          on: {
            go: [{ when: "unknownField == 'x'", to: 'missing_state' }],
          },
        },
      },
    };
    const raw = JSON.stringify(def, null, 2);
    const diags = validateStatechart(def, raw, { knownWorkflowIds: new Set(['run-ci-pipeline']) });
    const codes = diags.map((d) => d.code);
    expect(codes).toContain('C22');
    expect(codes).toContain('C32');
    expect(codes).toContain('C16');
    expect(codes).toContain('C17');
    expect(diags.every((d) => d.startLine >= 1 && d.endLine >= d.startLine)).toBe(true);
  });

  it('enforces workflow rules C2 (next+outcomes), C4 (enum exhaustiveness), C6 (foreach outputPath), C9 (outputPath grammar), C13 (onError warning)', async () => {
    const demo = new DemoStudioBackend();
    const steps = await demo.listDiscoverySteps();
    const wf: WorkflowDefinitionModel = {
      id: 'bad-wf',
      version: 1,
      inputLanguage: 'jsonpath',
      metadata: { displayName: 'Bad', description: 'Test', category: 'Test' },
      steps: [
        {
          id: 'step-a',
          stepType: 'run-ci-suite',
          outputPath: '$.ci[*].bad',
          next: 'step-b',
          outcomeFrom: '$.ci.verdict',
          outcomes: { passed: 'step-b' },
        },
        {
          id: 'step-b',
          stepType: 'foreach',
          foreach: '$.items',
          do: [{ id: 'child-1', stepType: 'send-notification', outputPath: '$.illegal' }],
        },
      ],
    };
    const raw = JSON.stringify(wf, null, 2);
    const diags = validateWorkflow(wf, raw, { knownSteps: steps, supportedLanguages: ['jsonpath', 'jmespath'] });
    const codes = diags.map((d) => d.code);
    expect(codes).toContain('C2');
    expect(codes).toContain('C4');
    expect(codes).toContain('C6');
    expect(codes).toContain('C9');
    expect(codes).toContain('C13');
  });

  it('enforces C12 resource ID guard', () => {
    expect(validateResourceId('')).not.toBeNull();
    expect(validateResourceId('a/b')).not.toBeNull();
    expect(validateResourceId('x'.repeat(201))).not.toBeNull();
    expect(validateResourceId('feat-1042')).toBeNull();
  });

  it('evaluates JMESPath guards and simulates first-match transitions', () => {
    expect(evaluateJmesGuard("riskTier == 'high' && approvals < `2`", { riskTier: 'high', approvals: 1 })).toBe(true);
    expect(evaluateJmesGuard("riskTier == 'high' && approvals < `2`", { riskTier: 'high', approvals: 2 })).toBe(false);

    const def: StatechartDefinitionModel = {
      entityType: 'feature',
      version: 1,
      initial: 'draft',
      states: {
        draft: {
          on: {
            approve: [
              { when: "riskTier == 'high'", to: 'review' },
              { to: 'building' },
            ],
          },
        },
        review: { on: {} },
        building: { on: {} },
      },
    };
    const res = simulateStatechartEvent(def, 'draft', { riskTier: 'low' }, 'approve');
    expect(res.status).toBe('applied');
    expect(res.to).toBe('building');
  });

  it('produces Dagre layouts and Discovery JSON schemas', async () => {
    const demo = new DemoStudioBackend();
    const [caps, steps, wfs, scDetail, wfDetail] = await Promise.all([
      demo.getCapabilities(),
      demo.listDiscoverySteps(),
      demo.listDiscoveryWorkflows(),
      demo.getLatestDefinition('feature-delivery'),
      demo.getLatestDefinition('run-ci-pipeline'),
    ]);
    const scSchema = buildStatechartJsonSchema(wfs, caps);
    const wfSchema = buildWorkflowJsonSchema(steps, caps);
    expect(scSchema['title']).toBe('Shokunin Statechart Definition');
    expect(wfSchema['title']).toBe('Shokunin Workflow Definition');

    const scLayout = layoutStatechartGraph(JSON.parse(scDetail.text));
    const wfLayout = layoutWorkflowGraph(JSON.parse(wfDetail.text));
    expect(Object.keys(scLayout).length).toBeGreaterThan(3);
    expect(Object.keys(wfLayout).length).toBeGreaterThan(3);
  });

  it('supports idempotent command replay and activity route-back in DemoStudioBackend', async () => {
    const demo = new DemoStudioBackend();
    const created = await demo.createEntity({
      id: 'feat-test-1',
      definitionId: 'feature-delivery',
      data: { title: 'Test', riskTier: 'low', approvals: 2 },
    });
    expect(created.state).toBe('draft');

    const r1 = await demo.submitCommand('feat-test-1', { commandId: 'cmd-1', event: 'prd.approved', payload: {} });
    expect(r1.status).toBe('applied');

    // Exact replay returns stored receipt
    const r2 = await demo.submitCommand('feat-test-1', { commandId: 'cmd-1', event: 'prd.approved', payload: {} });
    expect(r2.commandId).toBe('cmd-1');

    // Conflicting fingerprint throws 409
    await expect(
      demo.submitCommand('feat-test-1', { commandId: 'cmd-1', event: 'feature.cancelled', payload: {} }),
    ).rejects.toThrow(/409/);
  });
});
