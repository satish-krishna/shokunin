# Rules and complex validation — design

**Status:** design, not built. Third of three related specs; depends on the domain versioning model.

**Build order:** after Slice 5 (auth) and after the domain versioning model. The auth dependency is hard here, not advisory — see "Security".

## The problem

The statechart makes two kinds of decision over entity data today, and both are deliberate:

- `TransitionResolver` evaluates JMESPath first-match guards to choose a transition (ADR-0017).
- `DataSchemaValidator` type-checks entity data against the definition's `dataSchema` before a write persists.

Neither covers business process rules, and the validator has a specific, narrow gap.

**What `DataSchemaValidator` can already do, and is not being used for.** It runs NJsonSchema 11.6.1 over whatever the `dataSchema` document says, so `if`/`then`/`else`, `dependentRequired`, `oneOf`, `anyOf` and `not` are all available today. A large share of what people mean by "validation beyond JSON Schema" — conditional requiredness, "if status is X then Y must be present" — is expressible in the schema this system already evaluates.

**What it genuinely cannot do.** JSON Schema has no way to compare two fields to each other (`endDate > startDate`), no arithmetic, and no way to reach outside the document being validated. That is the real gap, and it is much smaller than "we need a rules engine for validation".

Scoping the rules layer to that gap, plus business process rules, is what keeps a second mechanism from swallowing the first.

## Scope

**In scope:** business process rules, and validation requiring cross-field comparison or computation.

**Explicitly out of scope: step decisioning.** Choosing which transition applies stays with `TransitionResolver` and `ValueOutcome` routing. This design adds no second router. That exclusion was considered and made deliberately: a rules engine that can also route would create two sources of truth for "which transition applies", and a reader would have to know which mechanism governed a given decision.

## The decision

**Microsoft Rules Engine, with two constraints applied as design requirements rather than preferences.**

The objections were raised and overruled, and are recorded here so the tradeoff is visible to the next reader rather than rediscovered:

- Rules are expressed as lambda expressions evaluated through dynamic LINQ, so a rule is **code compiled at runtime**, not data. That is an execution surface fed by text published through the catalog endpoint.
- Its expression syntax is a further dialect alongside JSONPath (binding), JMESPath (guards) and Scriban (transformations).
- Its rules-with-actions workflow model overlaps what workflow-core already provides.

JSON Logic was proposed as the alternative — data rather than code, nothing compiled, JSON-native — and rejected as insufficiently expressive for business process rules. That is a legitimate call: the narrowed scope is where JSON Logic would have been adequate, and business process is where it would not.

### Constraint 1: one dialect per rule set

A rule set declares its expression language once, at the top, and every rule in it uses that language. Custom operators that switch dialect per rule — a JMESPath operator here, a JSON Logic operator there — are excluded.

The reason is the same one behind `IBinderRegistry` failing fast on an unknown language name instead of defaulting: an expression evaluated by the wrong grammar does not error, it silently means something else. A file where a reader cannot tell which grammar a given line uses without checking its operator is that hazard by construction.

### Constraint 2: no non-deterministic evaluation

Same reasoning as the transformation steps, and the same hard requirement. ADR-0022's recovery re-runs steps; a rule that reads ambient clock, environment or randomness can reach a different verdict on replay than the one already acted on. Anything time-dependent is passed in as an input, so the value lives in workflow data and a replay sees the same one.

## Shape

One step type, `EvaluateRulesStep`, registered through the existing `IStepTypeRegistry`, living in its own `Shokunin.Rules.MicrosoftRulesEngine` assembly referenced by hosts that want it. Same packaging rule as `Shokunin.Workflows.Http` and the ADR-0021 adapters: optional integration, its own package, chosen at the composition root, never auto-discovered.

Rule sets are referenced by **alias**, resolved through the domain manifest to a pinned artifact, exactly as transformations are. Rule text is never inlined in step config.

The step's output is a verdict written into workflow data — which rules passed, which failed, and why. It is data the next step can route on through the existing `ValueOutcome` mechanism, which keeps routing where it already lives.

Statecharts get it for free through the activity spine, as with transformations.

## Validation: extend the schema first

Before a rule set is reached for, the design's position is that `dataSchema` should carry everything JSON Schema can express. The rules layer covers the residue — cross-field comparison and computation — and not the parts NJsonSchema already handles.

This is worth enforcing socially rather than mechanically: a lint or a review note, not a build error, because "could this have been a schema constraint" is a judgement call. But a rules layer that quietly reimplements required-field checking is how the second mechanism swallows the first.

## Security

**This is the reason Slice 5 must land first, and it is not a soft dependency.**

Rules arrive as text through the definition catalog endpoint and are compiled into executable expressions in the host process. Today that endpoint has no authentication. Shipping this before auth means anyone who can reach the endpoint can execute expressions in the service.

Even after auth, "can publish a domain" becomes a materially more privileged capability than it is today, and that should be an explicit authorization decision in Slice 5's design rather than something inherited by accident from a library choice made here.

The implementation should additionally constrain the expression surface — the set of types and members a rule can reach — rather than relying on the default. That constraint belongs in the implementation plan, informed by what the library actually permits.

## Error handling

A rule evaluation failure — a malformed rule, a missing input, a compilation error — is a step failure with `ErrorBehavior = Terminate`, never uncapped retry (ADR-0009).

A rule *evaluating to false* is not a failure. It is a verdict, and the difference matters: a failed evaluation means the system could not decide, while a false verdict means it decided no. Conflating them would let a broken rule read as a business rejection.

Rules compile at definition load where the library allows it, matching the loader's fail-fast philosophy, so a malformed rule surfaces at `Load()` rather than mid-transition.

## Testing

- A rule set evaluates to the expected verdict for given entity data, on both providers through the dual-provider seam.
- A cross-field comparison JSON Schema cannot express — the motivating gap — is proven to work.
- A false verdict and a failed evaluation are distinguishable to the caller, asserted as observable behaviour rather than internal state.
- A rule reading a banned non-deterministic source fails at load, watched failing before the guard exists.
- A rule set pinned at `@2` keeps producing the same verdict after `@3` is published.
- A malformed rule fails at `Load()`, not at run.
- A rule set declaring two dialects is rejected at load, per constraint 1.

## Deliberately excluded

- No routing or transition selection. Guards keep that job.
- No inline rule text in step config. Aliases only.
- No per-operator dialect switching.
- No hot reload. Rule sets pin with the domain, per the versioning spec; live correction, if wanted later, arrives as the explicit rebase operation named there.
