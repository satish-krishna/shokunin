# 1. Split the engine library from the deployable service

Status: accepted

## Context

This began as an argument — a new hire pushing self-hosted Temporal against our workflow-core setup, citing Temporal's UI. The argument was wrong on its merits for our workloads, but it surfaced a real opportunity underneath it: an opinionated, schema-driven orchestration engine built on unmodified workflow-core. Two different things want to exist. One is a reusable engine: the JSON-to-`WorkflowDefinition` loader, the path binders, the scoped serializer, and the step machinery. The other is a deployable product: a service with a UI and the full orchestration experience. Conflate them and the engine can only ever run inside the one product, while the product's hosting and UI concerns leak back into the engine and make it un-reusable and hard to test.

## Decision

We split into two.

`Switchyard.Workflows` is the engine library: the schema-driven loader, binders, serializer, and step machinery over unmodified workflow-core. No hosting, no UI, no product opinions. It was built first, deliberately — proving the fork-free foundation across four spikes needed nothing but the library.

`Switchyard` is the deployable service: templated from dotnet-jig, carrying the UI and the full orchestration product, consuming `Switchyard.Workflows` as its Workflows module.

The library adopts dotnet-jig's cross-cutting conventions — the ADR practice, US-English docs — but not its `Domain`/`Application`/`Transport`/`Infrastructure` module layering. It is a focused, feature-organized library, not a modular monolith slice; that layering belongs to the service that hosts it, not to the engine.

## Consequences

The engine is reusable outside the one product and testable without standing up a service — the entire v1 loader is being built and verified against an in-process host and an ephemeral Mongo, no UI in sight. The cost is two build targets and the discipline of keeping product concerns out of the library: the day a UI assumption or a hosting dependency lands in `Switchyard.Workflows`, the split has quietly failed.

Enforced by: no gate yet. The library's project references pull in workflow-core and its persistence, and nothing from a UI or service framework — a candidate for a future machine-checked boundary, the way the service repo will gate its own module edges.
