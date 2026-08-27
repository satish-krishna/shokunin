# Domain versioning model — design

**Status:** design, not built. First of three related specs; the other two depend on this one.

**Build order:** after Slice 5 (auth). See "Prerequisites".

## The problem

An entity pins its definition version and runs that pinned text for its whole life (ADR-0031). That pin is load-bearing: `EntityInstance.DefinitionId`/`DefinitionVersion` are `init`-only, and `EfEntityStore.Save`/`SaveWithLog` deliberately omit both columns from their `SetProperty` lists, because a pin a transition could rewrite is not a pin.

Two new capabilities — transformations and rule sets (specs 2 and 3) — need configuration that is authored outside a single statechart and reused across domains. A `reshape-order` transformation or a `credit-policy` rule set should be referenced by several definitions rather than copy-pasted into each.

That reuse requirement is what breaks the current model. The definition is the pinning unit, so anything outside the definition is outside the pin. An entity pinned to definition v3 would run v3's statechart against whatever rules happen to exist today, and two entities created a month apart on the same pinned definition could behave differently. The pin would still hold and would no longer mean what it says.

## The decision

**The domain, not the definition, becomes the versioned unit an entity pins. Everything a domain references is pinned by id and version.**

A domain manifest is a catalog artifact naming exactly one statechart definition, zero or more transformations, and zero or more rule sets, each at a specific version. An entity pins `DomainId` and `DomainVersion` at create, and every artifact it uses is resolved through that manifest.

Nothing floats. An earlier draft of this design had rule sets resolve to their latest version so a policy correction could reach in-flight entities. That was rejected, and the reasoning is worth keeping because it is the crux of the whole design:

- **Audit.** A `TransitionRecord` records what happened, not which policy decided it. With floating rules, "why was this rejected in March" is unanswerable without a separate version-stamping mechanism. With a pinned domain, the entity's own pin is the answer.
- **Replay.** ADR-0014's split step and ADR-0022's recovery deliberately re-run the side-effecting half after a crash. Under floating rules, `ApplyTransitionStep` could evaluate policy v4 and a replay evaluate v5, so a transition that already committed re-decides differently. Under floating transformations it is worse: the *data persisted to the entity* would depend on when the replay happened rather than on what the entity is.
- **Stranding.** A tightened validation rule reaches in-flight entities immediately and can make an entity invalid mid-flight, unable to transition anywhere. A pinned domain cannot do this. A shared rule set referenced by six domains could do it to all six at once.

Live correction is not lost, only made explicit. See "Rebase" below.

## Shape

The manifest is a catalog artifact in the same shape the catalog already enforces: immutable, versioned by `(id, version)` with the existing unique index, soft-deprecated rather than deleted.

```json
{
  "id": "order-fulfilment",
  "version": 4,
  "statechart": { "id": "order", "version": 7 },
  "transformations": [
    { "alias": "toCarrierRequest", "id": "reshape-order", "version": 3 }
  ],
  "ruleSets": [
    { "alias": "creditPolicy", "id": "credit-policy", "version": 2 }
  ]
}
```

Definitions reference transformations and rule sets by **alias**, never by id and version directly. The manifest is the only place a version appears, so adopting a new transformation version is one edit in one file, and a definition cannot silently disagree with its domain about which version it meant.

`EntityInstance` gains `DomainId` and `DomainVersion`, both `init`-only for the same reason the existing pin is, and both omitted from every `SetProperty` list. `DefinitionId`/`DefinitionVersion` remain, derived from the manifest at create and kept because the transition path reads them on every load; they become a denormalised copy of what the manifest said, not a second source of truth.

Resolution happens in `StatechartCatalog`, which already resolves a definition for an entity through `IDefinitionTextResolver` and caches the compiled result. It gains a manifest resolution ahead of the definition lookup. The compiled cache key becomes the domain's `(id, version)` rather than the definition's.

## What this does not change

`TransitionResolver` and its JMESPath guards (ADR-0017) are untouched. Step decisioning and outcome routing stay exactly where they are; this design adds no second router and no competing source of truth for "which transition applies".

`DataSchemaValidator` is untouched. It remains the validate-on-write type check against the definition's own `dataSchema`, and NJsonSchema remains its engine.

The one hard rule is unaffected: none of this touches workflow-core, forked or otherwise.

## Rebase, deliberately deferred

Pinning gives up the ability for a policy correction to reach entities already in flight. The escape hatch is an explicit operation — move a set of entities from `domain@v` to `domain@v+1` — which is an audited, intentional act that lands in the transition log rather than silent drift.

It is **not** part of this spec. It is named here so the design does not foreclose it: because the pin is a plain `init`-only value resolved at create, a rebase is a write of two columns plus a log entry, not a redesign.

## Prerequisites

**Slice 5 (auth) must land first.** Spec 3 introduces runtime evaluation of expressions published through the catalog endpoint, and that endpoint is unauthenticated today. Even with this spec alone, "can publish a domain" becomes "can change the behaviour of every entity created afterwards", which is a privilege that needs an identity attached to it.

## Migration

Existing entities carry `DefinitionId`/`DefinitionVersion` and no domain. Two options, to be decided in the implementation plan rather than here:

- Backfill a synthetic single-statechart domain per existing definition, so every entity has a pin of the new shape.
- Treat a null `DomainId` as "resolve by definition, legacy path", accepting a permanent branch.

The first is preferred; the second is recorded because the first requires a data migration on both providers and the analyzer rule `SK0007` constrains how identity is minted for the new rows.

## Testing

The properties worth proving, in the repo's existing idioms:

- A manifest is immutable once published: republishing `(id, version)` conflicts, exactly as definitions do. Belongs in the shared contract-test shape so it runs on Postgres and Mongo both.
- An entity created against `domain@4` keeps resolving `domain@4` after `domain@5` is published — the pin's central property, and the direct analogue of ADR-0031's existing test.
- A transformation or rule set version referenced by a manifest cannot be deprecated out from under an entity that pins it.
- Crash recovery re-runs a step and resolves the same artifact versions it resolved originally. This is the property floating versions would have broken, so it should be asserted rather than assumed.
- Model drift: a new `DbContext` or new columns need the `EfModelDriftGate` fact, per CLAUDE.md — index and constraint drift is otherwise completely silent.

## Open questions

- Does the manifest live in the existing `Shokunin.Modules.Definitions` module, or its own? It is a catalog artifact with the same lifecycle, which argues for the existing module; it is also a distinct concept with its own endpoints, which argues against.
- Should `DefinitionId`/`DefinitionVersion` survive on the entity at all, or should every read go through the manifest? Keeping them is a denormalisation for the hot path; removing them eliminates a way for the two to disagree.
