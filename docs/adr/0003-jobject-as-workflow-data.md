# 3. Carry workflow data as a JObject

Status: superseded by ADR-0035

Superseded by [ADR-0035](0035-system-text-json-and-string-enums.md), which replaces `Newtonsoft.Json.Linq.JObject` with `System.Text.Json.Nodes.JsonObject` across the engine and service while keeping JSON as the canonical workflow-data carrier.

## Context

The engine carries data between steps. Two models were possible: a typed .NET DTO as the workflow data, or a JSON document. A schema-driven engine — where each step declares its input and output JSON schema and deserializes to its own DTOs internally — wants JSON as the canonical carrier. Persistence forced the decision. When the workflow data is a POCO that wraps a `JObject`, workflow-core's `DataObjectSerializer` hits a null-reference in `GetTypeNameFromXPath` and its `ObjectSerializer` allow-list rejects the dynamic content. The wrapping does not survive the round trip.

## Decision

The workflow data model is a Newtonsoft `JObject` directly — `IWorkflow<JObject>`, never a POCO wrapping a JObject. One JSON implementation, Newtonsoft, chosen and pinned; we do not carry System.Text.Json in the engine as well. Steps bind over the JObject through path expressions (see ADR-0005) and deserialize to their own DTOs internally, at the step boundary.

## Consequences

The data model is uniform, schema-addressable, and — through a scoped serializer (ADR-0006) — survives persistence through the stock Mongo provider. The cost is Newtonsoft everywhere in the engine, and no compile-time typing of the workflow data itself. Typing lives at each step's edge, enforced by that step's declared schema, not by the carrier that flows between them.
