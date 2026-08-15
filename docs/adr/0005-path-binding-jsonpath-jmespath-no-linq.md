# 5. Path binding via JSONPath or JMESPath, declared per workflow, never LINQ

Status: accepted

## Context

Steps read their inputs from, and write their outputs to, the JObject through path expressions. The DSL's default is dynamic-LINQ — powerful, but string-eval, CVE-prone, and far more than addressing into a JSON document needs. JSONPath and JMESPath are purpose-built for exactly that. But they are not interchangeable: different syntax, and different absent-versus-null semantics. Which one a definition is written against is therefore a portability fact about that definition, not a deployment detail of the host that runs it.

## Decision

Path binding is done by a registry of binders keyed by language. The application registers the binders; each workflow definition declares its `inputLanguage`, at the workflow level only — no per-step override — defaulting to `jsonpath`. JMESPath is available alongside it. LINQ is deliberately not offered as a binder: no string-eval expression language lives in the binding path.

The field is named for its input scope on purpose. It governs the workflow's read expressions — `inputPath` and `outcomeFrom` — only. It does not govern `outputPath`, which is always JSONPath: writing is a location operation, not a query, and JMESPath is a read-only query language that cannot express a write target. Scoping the language to inputs removes the alternative — a language field that ostensibly governs writes too but is honored for only one of its values — and with it a whole class of load-time validation.

Selecting the language at application level only was considered and rejected as a portability trap. A definition authored for JSONPath would silently misbehave the moment it ran against a host whose default was JMESPath. The language travels in the definition so the definition is portable.

## Consequences

Definitions carry the language they were written against, so they run the same anywhere. The registry is a clean strategy seam for adding languages later. The cost is that the engine ships and maintains more than one binder and must document their semantic differences — most notably JMESPath collapsing an absent path to null, where JsonPathBinder returns null only on genuine no-match.

## Enforced by

The loader resolves `inputLanguage` against the registry at load time and fails fast on an unknown language. The v1 format has no per-step binding field, so step-level override is unrepresentable rather than merely discouraged. The resolved `IPathBinder` (not the language string) is then injected into each step's `Binder` property as a constant Input — the step body carries a ready-to-use binder, not a language name it would otherwise have to re-resolve against the registry on every execution.
