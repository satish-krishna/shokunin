# 0. Record architecture decisions

Status: accepted

## Context

This engine is a pile of deliberate, non-obvious calls: build on workflow-core instead of Temporal, carry JSON as the workflow data instead of a typed model, replace the DSL with a custom loader, scope a Mongo serializer instead of swapping the global one. Each was argued against real alternatives and real decompiled internals. Left in commit messages, a spike's FINDINGS file, or my own memory, that reasoning rots — the next person relitigates a settled question, or violates it without knowing it was ever decided.

## Decision

We record the load-bearing decisions as ADRs in `docs/adr/`, one file per decision, in the Nygard format: context, decision, consequences, and — where one exists — the gate that enforces it. We adopt this practice from the dotnet-jig service that will consume this library, so the engine and its host speak the same decision language.

This set is curated, not exhaustive. It captures the structural calls that shape the engine, not every small choice.

## Consequences

The decisions live next to the code and are the context a human or an agent reads before extending the engine. They are one more thing to keep in step with the code, which is the price of them being true rather than aspirational.
