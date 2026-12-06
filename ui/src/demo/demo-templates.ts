import {
  BLANK_STATECHART_TEMPLATE,
  BLANK_WORKFLOW_TEMPLATE,
  type StudioTemplateCatalog,
} from '../app/core/templates';

/**
 * Example starter blueprints used ONLY in standalone demo development (`app.config.ts`).
 * Excluded from the bare-bones `@satish-krishna/shokunin-studio` library package.
 */
export const DEMO_STUDIO_TEMPLATES: StudioTemplateCatalog = {
  statecharts: [
    BLANK_STATECHART_TEMPLATE,
    {
      id: 'expense-approval',
      name: 'Expense Approval',
      description: 'Amount-based manager/director approval routing with 48h SLA escalation.',
      category: 'Finance',
      create: () => ({
        id: 'expense-approval',
        definition: {
          entityType: 'expense',
          version: 1,
          metadata: {
            displayName: 'Expense Approval',
            description: 'Tracks employee expense claims with automatic manager and director routing by amount.',
            category: 'Finance',
            tags: ['approval', 'finance'],
          },
          dataSchema: {
            type: 'object',
            properties: {
              title: { type: 'string', description: 'Expense title' },
              amount: { type: 'number', description: 'Total amount in USD' },
              department: {
                type: 'string',
                enum: ['Engineering', 'Sales', 'Operations'],
                description: 'Cost center department',
              },
              receiptAttached: { type: 'boolean', description: 'Receipt uploaded' },
            },
            required: ['title', 'amount', 'department'],
          },
          initial: 'draft',
          states: {
            draft: {
              on: {
                'expense.submitted': [
                  { when: 'amount > `1000`', to: 'director_review' },
                  { to: 'manager_review' },
                ],
              },
            },
            manager_review: {
              deadline: { after: 'PT48H', emit: 'manager_review.timed_out' },
              on: {
                'expense.approved': [{ to: 'paid' }],
                'expense.rejected': [{ to: 'rejected' }],
                'manager_review.timed_out': [{ to: 'director_review' }],
              },
            },
            director_review: {
              on: {
                'expense.approved': [{ to: 'paid' }],
                'expense.rejected': [{ to: 'rejected' }],
              },
            },
            paid: { terminal: true, on: {} },
            rejected: { terminal: true, on: {} },
          },
        },
      }),
    },
    {
      id: 'support-ticket',
      name: 'Support Ticket',
      description: 'Priority triage with 4-hour SLA escalation and resolution.',
      category: 'Support',
      create: () => ({
        id: 'support-ticket',
        definition: {
          entityType: 'ticket',
          version: 1,
          metadata: {
            displayName: 'Support Ticket',
            description: 'Customer issue triage, escalation SLA, and resolution lifecycle.',
            category: 'Support',
            tags: ['support', 'sla'],
          },
          dataSchema: {
            type: 'object',
            properties: {
              subject: { type: 'string', description: 'Issue summary' },
              priority: {
                type: 'string',
                enum: ['low', 'medium', 'high', 'urgent'],
                description: 'Ticket urgency',
              },
              customerTier: {
                type: 'string',
                enum: ['standard', 'enterprise'],
                description: 'Customer plan tier',
              },
            },
            required: ['subject', 'priority'],
          },
          initial: 'new',
          states: {
            new: {
              deadline: { after: 'PT4H', emit: 'new.timed_out' },
              on: {
                'ticket.triaged': [
                  { when: "priority == 'urgent'", to: 'escalated' },
                  { to: 'investigating' },
                ],
                'new.timed_out': [{ to: 'escalated' }],
              },
            },
            investigating: {
              on: {
                'ticket.escalated': [{ to: 'escalated' }],
                'ticket.resolved': [{ to: 'resolved' }],
              },
            },
            escalated: {
              on: {
                'ticket.resolved': [{ to: 'resolved' }],
              },
            },
            resolved: { terminal: true, on: {} },
          },
        },
      }),
    },
  ],
  workflows: [
    BLANK_WORKFLOW_TEMPLATE,
    {
      id: 'ci-verification-activity',
      name: 'CI Verification Activity',
      description: 'Runs CI checks, branches on verdict, notifies on failure, and emits statechart events.',
      category: 'Delivery',
      create: () => ({
        id: 'ci-verification',
        definition: {
          id: 'ci-verification',
          version: 1,
          inputLanguage: 'jsonpath',
          metadata: {
            displayName: 'CI Verification Activity',
            description: 'Runs automated CI suite and routes outcome back to the parent statechart.',
            category: 'Delivery',
            emittedEvents: [
              { event: 'build.succeeded', description: 'CI suite passed.' },
              { event: 'build.failed', description: 'CI suite failed or was flaky.' },
            ],
          },
          steps: [
            {
              id: 'run-ci',
              stepType: 'run-ci-suite',
              inputPath: '$.ciInput',
              outputPath: '$.ci',
              outcomeFrom: '$.ci.verdict',
              outcomes: {
                passed: 'emit-passed',
                flaky: 'notify-failure',
                failed: 'notify-failure',
              },
              onError: {
                behavior: 'retry',
                retryInterval: '00:00:30',
                maxRetries: 3,
                onExhausted: 'suspend',
              },
            },
            {
              id: 'notify-failure',
              stepType: 'send-notification',
              inputPath: '$.alert',
              outputPath: '$.alertOut',
              next: 'emit-failed',
              onError: {
                behavior: 'retry',
                retryInterval: '00:00:15',
                maxRetries: 1,
                onExhausted: 'terminate',
              },
            },
            {
              id: 'emit-passed',
              stepType: 'emit-activity-event',
              inputPath: '$.passOutcome',
              outputPath: '$.result',
              onError: { behavior: 'suspend' },
            },
            {
              id: 'emit-failed',
              stepType: 'emit-activity-event',
              inputPath: '$.failOutcome',
              outputPath: '$.result',
              onError: { behavior: 'suspend' },
            },
          ],
        },
      }),
    },
    {
      id: 'http-notify-pipeline',
      name: 'Webhook & Notification',
      description: 'Calls an external HTTP endpoint with retries and sends a completion notification.',
      category: 'Integration',
      create: () => ({
        id: 'webhook-notify',
        definition: {
          id: 'webhook-notify',
          version: 1,
          inputLanguage: 'jsonpath',
          metadata: {
            displayName: 'Webhook & Notification',
            description: 'Calls a webhook API and dispatches a team alert.',
            category: 'Integration',
            emittedEvents: [],
          },
          steps: [
            {
              id: 'call-api',
              stepType: 'http-call',
              inputPath: '$.request',
              outputPath: '$.response',
              next: 'send-alert',
              onError: {
                behavior: 'retry',
                retryInterval: '00:00:30',
                maxRetries: 3,
                onExhausted: 'suspend',
              },
            },
            {
              id: 'send-alert',
              stepType: 'send-notification',
              inputPath: '$.notification',
              outputPath: '$.notificationResult',
              onError: { behavior: 'suspend' },
            },
          ],
        },
      }),
    },
  ],
};
