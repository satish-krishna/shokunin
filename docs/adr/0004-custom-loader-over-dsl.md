# 4. Replace the DSL with a custom JSON loader

Status: accepted

## Context

workflow-core ships WorkflowCore.DSL, a JSON-to-`WorkflowDefinition` loader. It fails us on two counts. Its `Inputs` binding runs on System.Linq.Dynamic.Core — a string-eval expression engine that is the wrong tool for addressing into a JSON document, and which (transitively, at DSL 3.14.0's pinned 1.3.0) carries CVE-2024-51417. And its format is not ours: it has no notion of step-owned input/output schemas, declarative outcome routing, or a workflow-level binding language — the things this engine is built around.

## Decision

Replace the DSL with a custom JSON loader that constructs `WorkflowDefinition` programmatically through public API. The loader maps our format to native workflow-core constructs with direct setter-delegate `Inputs` — no dynamic-LINQ, no string evaluation in the binding path.

The DSL is not ripped out. It coexists as a bridge until the custom loader is fully proven, and its CVE exposure is neutralized meanwhile by an explicit `System.Linq.Dynamic.Core` 1.6.0 override — the patched version — which Task 1 confirmed the coexisting DSL still runs under.

Reimplementing control structures — the DSL's one remaining draw — on our own binding model is a committed follow-on, not an open question. Keeping the DSL around for control flow would drag its separate expression language back in and force two incompatible binders to coexist; that awkwardness is exactly what this decision exists to remove.

## Consequences

We own the format and its evolution, and we drop the dynamic-LINQ attack surface from our binding path entirely. The cost is building and maintaining loader machinery that workflow-core otherwise gave us for free, plus the standing obligation to port control structures onto our binding model before the DSL can fully retire.

## Enforced by

The 1.6.0 override is a pinned `PackageReference`; Task 1's DSL-compatibility test runs a trivial DSL workflow under it and asserts a mutation inside the step body, so a silent break would fail the test.
