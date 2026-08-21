# 6. Scope the JObject serializer to workflow data only

Status: accepted

## Context

JObject workflow data has to persist through workflow-core's Mongo provider. The blunt fix is swapping `BsonDefaults.DynamicDocumentSerializer` globally. But the deployable service stores other things in Mongo, and a global swap changes how every dynamic or `object` document in the process serializes. That blast radius is unacceptable in a service that is more than the workflow engine.

## Decision

Register a `JObject` serializer scoped to exactly three members — `WorkflowInstance.Data`, `Event.EventData`, and `ExecutionPointer.EventData` — through a BsonClassMap member serializer per member, never the global `DynamicDocumentSerializer`. Force workflow-core's `MongoPersistenceProvider` to register the `WorkflowInstance` and `Event` class maps first (`RuntimeHelpers.RunClassConstructor`), then amend each one's member map (`GetMemberMap("Data")`/`GetMemberMap("EventData")`) in place before it freezes. `ExecutionPointer` has no pre-existing class map anywhere in workflow-core's own registration, so its map is registered fresh instead of amended. Guard every amendment with walls that throw if the class map is missing, the target member is missing, or the map is already frozen — a silent no-op here would mean data quietly not round-tripping.

The scope grew from one member to three after the kata-orchestration-spine's Task 4 publish-before-subscribe race test (`WaitForRaceTests`) exercised `IWorkflowHost.PublishEvent` with a JObject payload against Mongo for the first time. workflow-core persists that payload through two more `object`-typed members before a `waitFor` step ever sees it: `Event.EventData` (the published event's own persisted record) and, one hop later, `ExecutionPointer.EventData` (set by `EventConsumer.SeedSubscription` when it matches a stored event to a subscription). Both were rejected by the same restrictive `ObjectSerializer` allow-list `WorkflowInstance.Data` was originally scoped around. The `ExecutionPointer.EventData` case is the sharper trap: workflow-core's own `SeedSubscription` catches and merely logs that serialization exception, so an unamended member there degrades to a silent, indefinite hang — not a thrown error — which looks identical to the "workflow-core dropped the event" wall this design otherwise has to guard against.

## Consequences

JObject data and event payloads round-trip through the stock provider with zero effect on any other Mongo document type in the same process. The cost is timing-sensitivity: BsonClassMap freeze is a process-global, one-way latch, so registration must run before the first persist, and serializer tests need their own test assembly so one test's freeze does not contaminate another's. The three-member scope is also not assumed to be final: `ExecutionPointer` has three further `object`-typed members (`PersistenceData`, `ContextItem`, `Outcome`) left unamended because no test has ever put a raw JObject in them — a future feature that does will hit the identical exception and need the same one-member amendment, evidence-driven, not preemptive.

## Enforced by

A no-blast-radius negative test: a separate document type with an `object` payload, inserted through a plain driver collection in the same process, must decode as the driver default (`Dictionary<string,object>`), not as JObject. A grep confirms no global `DynamicDocumentSerializer` swap exists anywhere but doc comments.

`WaitForRaceTests.Event_published_before_subscription_still_resumes_the_workflow` is the behavioral proof for the two members added after the original decision: it round-trips a JObject event payload through `Event.EventData` and `ExecutionPointer.EventData` under real Mongo persistence — publishing before any subscriber exists, which forces workflow-core to write and later re-read the event through both members — and asserts the payload lands intact at the workflow's `waitFor` output path.

## 2026-08-20 note (persistence-provider rework, ADR-0021)

This ADR is a Mongo-adapter fact, not an engine fact. The scoped `JObject` BSON serializer (`ScopedWorkflowDataSerialization`, `JObjectBsonSerializer`) now lives in `Shokunin.Persistence.Mongo`, not in the engine library. The EF/Postgres adapter needs no equivalent: `Shokunin.Persistence.Postgres.Tests/WaitForOnPostgresTests.cs` proves the same `Event.EventData`/`ExecutionPointer.EventData` round-trip Task 6 closed against a real Postgres container, because EF's base provider stores `Data`/`EventData` as a JSON string blob that Json.NET round-trips natively — no per-member serializer registration required. See ADR-0021 for the full provider-adapter decision.
