# 6. Scope the JObject serializer to workflow data only

Status: accepted

## Context

JObject workflow data has to persist through workflow-core's Mongo provider. The blunt fix is swapping `BsonDefaults.DynamicDocumentSerializer` globally. But the deployable service stores other things in Mongo, and a global swap changes how every dynamic or `object` document in the process serializes. That blast radius is unacceptable in a service that is more than the workflow engine.

## Decision

Register a `JObject` serializer scoped to `WorkflowInstance.Data` only, through a BsonClassMap member serializer — never the global `DynamicDocumentSerializer`. Force workflow-core's `MongoPersistenceProvider` to register the `WorkflowInstance` class map first (`RuntimeHelpers.RunClassConstructor`), then amend `GetMemberMap("Data").SetSerializer(...)` before the map freezes. Guard the amendment with walls that throw if the class map is missing, the Data member is missing, or the map is already frozen — a silent no-op here would mean data quietly not round-tripping.

## Consequences

JObject data round-trips through the stock provider with zero effect on any other Mongo document type in the same process. The cost is timing-sensitivity: BsonClassMap freeze is a process-global, one-way latch, so registration must run before the first persist, and serializer tests need their own test assembly so one test's freeze does not contaminate another's.

## Enforced by

A no-blast-radius negative test: a separate document type with an `object` payload, inserted through a plain driver collection in the same process, must decode as the driver default (`Dictionary<string,object>`), not as JObject. A grep confirms no global `DynamicDocumentSerializer` swap exists anywhere but doc comments.
