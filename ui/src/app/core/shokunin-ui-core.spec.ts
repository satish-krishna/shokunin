import { describe, expect, it } from 'vitest';
import { DemoStudioBackend } from '../../demo/demo-studio-backend';
import {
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

  it('evaluates parenthesized JMESPath children.* rollup guards and accepts them in C17 validation', () => {
    const context = {
      data: { name: 'Auth' },
      children: {
        total: 2,
        active: 1,
        byState: { building: 1, closed: 1 },
        byStatus: { inProgress: 1, waitingOnHuman: 0, completed: 1, failed: 0, cancelled: 0 },
        byType: {
          feature: { total: 1, active: 1, byState: { building: 1 }, byStatus: { inProgress: 1 } },
          bug: { total: 1, active: 0, byState: { closed: 1 }, byStatus: { completed: 1 } },
        },
      },
    };
    expect(
      evaluateJmesGuard(
        "(children.byType.bug.active || `0`) == `0` && (children.byType.feature.byState.blocked || `0`) == `0` && children.byStatus.failed == `0`",
        context,
      ),
    ).toBe(true);
    expect(
      evaluateJmesGuard(
        "children.byType.bug.active > `0` || (children.byType.feature.byState.blocked || `0`) > `0`",
        context,
      ),
    ).toBe(false);

    const parentDef: StatechartDefinitionModel = {
      entityType: 'module',
      version: 1,
      dataSchema: {
        type: 'object',
        properties: { name: { type: 'string' } },
      },
      initial: 'idle',
      states: {
        idle: {
          on: {
            'child.changed': [
              { when: "(children.byType.bug.active || `0`) > `0`", to: 'degraded' },
              { when: "children.total > `0` && children.active == `0`", to: 'ready' },
            ],
          },
        },
        degraded: { on: {} },
        ready: { on: {} },
      },
    };
    const diags = validateStatechart(parentDef, JSON.stringify(parentDef, null, 2), { knownWorkflowIds: new Set() });
    expect(diags.filter((d) => d.code === 'C17')).toHaveLength(0);
  });

  it('produces Dagre layouts and Discovery JSON schemas for the hierarchy demo definitions', async () => {
    const demo = new DemoStudioBackend();
    const [caps, steps, wfs, appDef, modDef, featDef, bugDef, wfDetail] = await Promise.all([
      demo.getCapabilities(),
      demo.listDiscoverySteps(),
      demo.listDiscoveryWorkflows(),
      demo.getLatestDefinition('application'),
      demo.getLatestDefinition('module'),
      demo.getLatestDefinition('feature'),
      demo.getLatestDefinition('bug'),
      demo.getLatestDefinition('run-ci-pipeline'),
    ]);
    const scSchema = buildStatechartJsonSchema(wfs, caps);
    const wfSchema = buildWorkflowJsonSchema(steps, caps);
    expect(scSchema['title']).toBe('Shokunin Statechart Definition');
    expect(wfSchema['title']).toBe('Shokunin Workflow Definition');
    expect(caps.statechart.systemEvents.map((e) => e.event)).toContain('child.changed');

    for (const sc of [appDef, modDef, featDef, bugDef]) {
      const scLayout = layoutStatechartGraph(JSON.parse(sc.text));
      expect(Object.keys(scLayout).length).toBeGreaterThanOrEqual(3);
    }
    const wfLayout = layoutWorkflowGraph(JSON.parse(wfDetail.text));
    expect(Object.keys(wfLayout).length).toBeGreaterThan(3);
  });

  it('supports idempotent command replay, reserved child.* rejection, and upward child.changed trickle in DemoStudioBackend', async () => {
    const demo = new DemoStudioBackend();
    const created = await demo.createEntity({
      id: 'feat-test-1',
      definitionId: 'feature',
      parentId: 'mod-billing',
      data: { title: 'Test', branch: 'feat/test', expedite: false },
    });
    expect(created.state).toBe('backlog');
    expect(created.parentId).toBe('mod-billing');

    // Reserved child.* events cannot be submitted externally
    await expect(
      demo.submitCommand('mod-billing', { commandId: 'cmd-forged', event: 'child.changed', payload: {} }),
    ).rejects.toThrow(/400/);

    const r1 = await demo.submitCommand('feat-test-1', { commandId: 'cmd-1', event: 'build.start', payload: {} });
    expect(r1.status).toBe('applied');

    // Exact replay returns stored receipt
    const r2 = await demo.submitCommand('feat-test-1', { commandId: 'cmd-1', event: 'build.start', payload: {} });
    expect(r2.commandId).toBe('cmd-1');

    // Conflicting fingerprint throws 409
    await expect(
      demo.submitCommand('feat-test-1', { commandId: 'cmd-1', event: 'build.failed', payload: {} }),
    ).rejects.toThrow(/409/);

    // Complete feat-test-1 so mod-billing returns to ready
    await demo.submitCommand('feat-test-1', { commandId: 'cmd-2', event: 'build.passed', payload: {} });
    await demo.submitCommand('feat-test-1', { commandId: 'cmd-3', event: 'feature.complete', payload: {} });
    expect((await demo.getEntity('mod-billing')).state).toBe('ready');

    // Resolve seeded bug-token-leak & feat-sso under mod-auth → trickles up to mod-auth and app-core!
    expect((await demo.getEntity('mod-auth')).state).toBe('degraded');
    expect((await demo.getEntity('app-core')).state).toBe('degraded');

    await demo.submitCommand('bug-token-leak', { commandId: 'cmd-fix-1', event: 'fix.start', payload: {} });
    await demo.submitCommand('bug-token-leak', { commandId: 'cmd-fix-2', event: 'fix.verified', payload: {} });
    expect((await demo.getEntity('mod-auth')).state).toBe('building');
    expect((await demo.getEntity('app-core')).state).toBe('building');

    await demo.submitCommand('feat-sso', { commandId: 'cmd-sso-1', event: 'build.passed', payload: {} });
    await demo.submitCommand('feat-sso', { commandId: 'cmd-sso-2', event: 'feature.complete', payload: {} });
    expect((await demo.getEntity('mod-auth')).state).toBe('ready');
    expect((await demo.getEntity('app-core')).state).toBe('ready');

    // Creating a new bug under mod-billing immediately degrades mod-billing and app-core
    await demo.createEntity({
      id: 'bug-rounding',
      definitionId: 'bug',
      parentId: 'mod-billing',
      data: { title: 'Rounding mismatch', severity: 'high' },
    });
    expect((await demo.getEntity('mod-billing')).state).toBe('degraded');
    expect((await demo.getEntity('app-core')).state).toBe('degraded');
  });
});
