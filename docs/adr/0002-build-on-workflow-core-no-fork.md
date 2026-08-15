# 2. Build on unmodified workflow-core, no fork

Status: accepted

## Context

The trigger was an argument: Temporal versus workflow-core, with Temporal pushed largely for its UI. Judged on our actual workloads the argument collapses. Our workflows are not long-running; sync mode runs on the in-memory store, async mode on Mongo with our own lock-contention and polling. Temporal's durable-execution model and its operational cost — a server cluster with its own datastore to run and keep alive — buy durability we mostly do not need. Elsa was floated as a .NET-native alternative, but its execution and JSON models do not fit the schema-binding engine we want to build. workflow-core itself we are happy with — but its DSL and default binding carry foot-guns we have to route around.

## Decision

Build the engine on unmodified workflow-core 3.14.0.

Not Temporal — the operational cost buys durability our short workflows do not need. Not Elsa — its execution and JSON model do not fit schema binding. And explicitly not a fork of workflow-core: every customization goes through public extension points — custom `StepBodyAsync` bodies, programmatically constructed `WorkflowDefinition`s, scoped serializers, a custom loader. When a capability cannot be reached through public API, that is a wall to surface and design around, never a fork to cut.

## Consequences

We inherit workflow-core's persistence, retry, and step model, and we stay on its upstream upgrade path. The cost is living inside its extension seams: where a seam is missing — runtime routing that ignores string step ids is the sharpest example — we adapt at build time rather than patching the engine. The no-fork rule is the load-bearing constraint every other decision in this engine defends.

## Enforced by

No machine gate. The constraint is a standing review ruling in the build ledger: a task that cannot proceed through public API STOPS and reports the wall, rather than reaching into a forked copy of workflow-core.
