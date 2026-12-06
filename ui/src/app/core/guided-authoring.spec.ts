import {
  DEFAULT_STUDIO_TEMPLATES,
  WORKFLOW_FAILURE_PRESETS,
  applyFailurePreset,
  buildDefaultDataFromSchema,
  clearLocalDraftsForTests,
  coerceSchemaFieldValue,
  compileGuardModel,
  describeContainerStep,
  describeSlaDuration,
  detectFailurePreset,
  extractSchemaFormFields,
  formatSlaDuration,
  getLocalDraft,
  listLocalDrafts,
  parseGuardExpression,
  parseSlaDuration,
  removeLocalDraft,
  renameLocalDraft,
  resolveStatechartTemplates,
  resolveWorkflowTemplates,
  saveLocalDraft,
  summarizeStatechartPlainEnglish,
  summarizeWorkflowPlainEnglish,
  validateDataAgainstSchema,
} from './index';
import type { DataSchemaModel, StatechartDefinitionModel, WorkflowDefinitionModel } from './models';

describe('Guided Authoring Core Utilities', () => {
  beforeEach(() => {
    clearLocalDraftsForTests();
  });

  describe('guided-statechart guards & SLA helpers', () => {
    const schema: DataSchemaModel = {
      type: 'object',
      properties: {
        amount: { type: 'number' },
        priority: { type: 'string', enum: ['low', 'high', 'urgent'] },
        approved: { type: 'boolean' },
      },
      required: ['amount', 'priority'],
    };

    it('round-trips structured AND/OR guards over declared schema fields', () => {
      const expr = "amount > `1000` && priority == 'urgent'";
      const parsed = parseGuardExpression(expr, schema);
      expect(parsed.kind).toBe('structured');
      if (parsed.kind === 'structured') {
        expect(parsed.combinator).toBe('and');
        expect(parsed.clauses).toHaveLength(2);
      }
      expect(compileGuardModel(parsed, schema)).toBe(expr);

      const orExpr = "priority == 'high' || approved == `true`";
      const parsedOr = parseGuardExpression(orExpr, schema);
      expect(parsedOr.kind).toBe('structured');
      if (parsedOr.kind === 'structured') {
        expect(parsedOr.combinator).toBe('or');
      }
      expect(compileGuardModel(parsedOr, schema)).toBe(orExpr);
    });

    it('recognizes hierarchy presets and preserves complex JMESPath losslessly', () => {
      const presetParsed = parseGuardExpression('children.active == `0`', schema);
      expect(presetParsed.kind).toBe('preset');
      expect(compileGuardModel(presetParsed, schema)).toBe('children.active == `0`');

      const complex = '(children.byType.bug.active || `0`) == `0` && amount >= `500`';
      const customParsed = parseGuardExpression(complex, schema);
      expect(customParsed).toEqual({ kind: 'custom', raw: complex });
      expect(compileGuardModel(customParsed, schema)).toBe(complex);
    });

    it('parses and formats standard SLA durations while preserving custom ISO values', () => {
      expect(parseSlaDuration('PT48H')).toEqual({ isStandard: true, amount: '48', unit: 'H', raw: 'PT48H' });
      expect(formatSlaDuration('30', 'M')).toBe('PT30M');
      expect(formatSlaDuration('2', 'D')).toBe('P2D');
      expect(describeSlaDuration('PT4H')).toBe('4 hours');
      expect(parseSlaDuration('PT1H30M').isStandard).toBe(false);
    });

    it('summarizes a statechart in plain English', () => {
      const def: StatechartDefinitionModel = {
        entityType: 'expense',
        version: 1,
        metadata: { displayName: 'Expense Approval' },
        dataSchema: schema,
        initial: 'draft',
        states: {
          draft: {
            deadline: { after: 'PT24H', emit: 'draft.timed_out' },
            on: { 'draft.timed_out': [{ to: 'done' }] },
          },
          done: { terminal: true, on: {} },
        },
      };
      const lines = summarizeStatechartPlainEnglish(def);
      expect(lines.some((l) => l.includes('Expense Approval'))).toBe(true);
      expect(lines.some((l) => l.includes('24 hours'))).toBe(true);
      expect(lines.some((l) => l.includes('done'))).toBe(true);
    });
  });

  describe('guided-workflow presets & container summaries', () => {
    it('detects standard presets and preserves custom compensation policies losslessly', () => {
      const retry3 = WORKFLOW_FAILURE_PRESETS.find((p) => p.id === 'retry3')!.onError;
      expect(detectFailurePreset(retry3)).toBe('retry3');
      expect(applyFailurePreset('suspend')).toEqual({ behavior: 'suspend' });

      const custom = {
        behavior: 'retry',
        retryInterval: '00:02:00',
        maxRetries: 5,
        onExhausted: 'compensate',
        compensateWith: 'rollback-step',
      };
      expect(detectFailurePreset(custom)).toBe('custom');
      expect(applyFailurePreset('custom', custom)).toEqual(custom);
    });

    it('describes container steps and summarizes workflow', () => {
      const wf: WorkflowDefinitionModel = {
        id: 'ci-wf',
        version: 1,
        metadata: {
          displayName: 'CI Pipeline',
          description: 'Runs CI',
          category: 'Delivery',
          emittedEvents: [{ event: 'build.succeeded' }],
        },
        steps: [
          { id: 'loop', stepType: 'foreach', foreach: '$.items', do: [{ id: 's1', stepType: 'http-call' }] },
        ],
      };
      expect(describeContainerStep(wf.steps[0])).toContain('$.items');
      const summary = summarizeWorkflowPlainEnglish(wf, []);
      expect(summary.some((s) => s.includes('build.succeeded'))).toBe(true);
      expect(summary.some((s) => s.includes('control-flow container'))).toBe(true);
    });
  });

  describe('draft-storage namespacing', () => {
    it('isolates drafts per backend namespace and supports save, rename, and remove', () => {
      saveLocalDraft('statechart', 'live:https://a.example', {
        id: 'draft-1',
        isNew: true,
        baseVersion: null,
        displayName: 'Alpha',
        text: '{}',
      });
      saveLocalDraft('statechart', 'live:https://b.example', {
        id: 'draft-2',
        isNew: true,
        baseVersion: null,
        displayName: 'Beta',
        text: '{}',
      });

      expect(listLocalDrafts('statechart', 'live:https://a.example').map((d) => d.id)).toEqual(['draft-1']);
      expect(listLocalDrafts('statechart', 'live:https://b.example').map((d) => d.id)).toEqual(['draft-2']);

      renameLocalDraft('statechart', 'live:https://a.example', 'draft-1', 'expense-flow');
      expect(getLocalDraft('statechart', 'live:https://a.example', 'expense-flow')?.displayName).toBe('Alpha');

      removeLocalDraft('statechart', 'live:https://a.example', 'expense-flow');
      expect(listLocalDrafts('statechart', 'live:https://a.example')).toHaveLength(0);
    });
  });

  describe('schema-form & bare-bones templates', () => {
    it('extracts fields, coerces types, and validates required fields', () => {
      const schema: DataSchemaModel = {
        type: 'object',
        properties: {
          title: { type: 'string', description: 'Short title' },
          amount: { type: 'number' },
          priority: { type: 'string', enum: ['low', 'high'] },
          urgent: { type: 'boolean' },
        },
        required: ['title', 'amount'],
      };
      const fields = extractSchemaFormFields(schema);
      expect(fields.map((f) => f.kind)).toEqual(['string', 'number', 'enum', 'boolean']);

      const defaults = buildDefaultDataFromSchema(schema);
      expect(defaults['priority']).toBe('low');
      expect(defaults['urgent']).toBe(false);

      expect(coerceSchemaFieldValue(fields[1], '42.5')).toBe(42.5);
      const errs = validateDataAgainstSchema(schema, { title: '', amount: 10 });
      expect(errs['title']).toContain('required');
      expect(errs['amount']).toBeUndefined();
    });

    it('keeps packaged default templates strictly bare (Start Blank only) while supporting host injection', () => {
      expect(DEFAULT_STUDIO_TEMPLATES.statecharts.map((t) => t.id)).toEqual(['blank']);
      expect(DEFAULT_STUDIO_TEMPLATES.workflows.map((t) => t.id)).toEqual(['blank']);

      const customCatalog = {
        statecharts: [
          {
            id: 'dojo-task',
            name: 'Dojo Task',
            description: 'Host-provided template',
            create: () => DEFAULT_STUDIO_TEMPLATES.statecharts[0].create(),
          },
        ],
        workflows: [],
      };
      expect(resolveStatechartTemplates(customCatalog).map((t) => t.id)).toEqual(['blank', 'dojo-task']);
      expect(resolveWorkflowTemplates(customCatalog).map((t) => t.id)).toEqual(['blank']);
    });
  });
});
