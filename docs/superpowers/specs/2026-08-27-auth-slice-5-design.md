# Slice 5 — authentication, authorization and tenancy — design

**Status:** design, not built. This is the next slice to implement.

**Blocks:** the domain versioning, transformation and rules specs all name this as a hard prerequisite.

## The problem

Every endpoint shipped in slices 1 through 4 is open. Eleven routes across three modules answer any caller who can reach them, and every entity, command, definition and transition record is globally visible.

`ICurrentUser` has existed as the seam since Slice 0, but the only implementation that ever populates it is `HeaderCurrentUser`, gated behind `Security:AllowActorHeader`, true only in `appsettings.Development.json`. It reports `IsAuthenticated` false on purpose, because a header is an attribution rather than an authentication and saying otherwise would be the lie the seam exists to avoid.

ADR-0027 already committed to what happens here: `HeaderCurrentUser`, `Security:AllowActorHeader` and the development settings entry are **deleted when this slice ships**. That is a commitment being honoured, not a decision being revisited.

The ROADMAP also carries one specific defect deferred into this slice: command ids are globally scoped, client-supplied and unauthenticated, so `GET /v1/commands/{id}` discloses another submitter's `entityId`, `event` and `detail` on a guessed id, and a squatted id conflicts a legitimate caller's later submission.

## Decisions

**Callers are of two kinds and they differ.** Humans acting through an interactive surface, and services acting for automation, with different capabilities. `ICurrentUser.Actor` already documents this shape — its examples are `"user:pm"` and `"svc:kata-runner"`.

**Authentication is OIDC bearer validation against Keycloak.** Shokunin validates tokens and never issues them or stores credentials. Users arrive with authorization-code tokens, services with client-credentials tokens, so there is one validation path and one token shape. Key rotation and revocation are the provider's concern.

**The tenant is a Keycloak Organization**, in one realm, surfaced as the `organization` claim. One realm means one issuer and therefore one configured authority, which is what keeps the single-validation-path property above true. A realm per tenant was rejected for exactly that reason: it would require multi-issuer validation with dynamic authority resolution, trading real complexity for isolation the application layer already provides.

**The isolation boundary is the tenant.** Entities, commands, transition records and definitions all belong to an organisation, and every read filters on the caller's tenant.

**Tenant filtering is enforced inside the persistence adapters**, not at call sites, and proven by a shared contract test that runs against every provider.

**Definitions are tenant-scoped**, like everything else. A tenant publishes and sees only its own. This keeps one filtering rule for every artifact class rather than an asymmetry a reader has to remember, and it constrains the domain versioning spec: reuse of transformations and rule sets is *within* a tenant, never across.

**Forgetting to authorize an endpoint is a build error.**

## Identity and the seam

`ICurrentUser` gains `TenantId` and keeps everything else. It stays a small shape and deliberately not a `ClaimsPrincipal`, so HTTP and claims never reach a module — that property is the reason the seam exists and this slice does not weaken it.

The host owns the single implementation that knows where identity came from. A `JwtCurrentUser` maps validated claims onto the seam: subject and client id to `Actor`, the tenant claim to `TenantId`, the scope claim to `Scopes`.

`Actor` is `user:{sub}` for a human principal and `svc:{client_id}` for a service one. Principal kind carries **no authorization logic**: a service is simply a principal holding different scopes, so there is no second code path to keep correct. The kind survives in `Actor` for audit, which is where it is useful and harmless.

`AnonymousCurrentUser` remains, and is what a genuinely public endpoint sees. `HeaderCurrentUser`, `SecurityOptions.AllowActorHeader`, and the `appsettings.Development.json` entry are deleted.

## Authorization

Scopes are verbs over resource classes: `definitions:read`, `definitions:publish`, `entities:read`, `entities:write`, `commands:submit`, `commands:read`. The exact list is settled during implementation against the eleven existing routes; what this design fixes is the shape.

**Default deny.** A request without a valid token is rejected at the pipeline before reaching an endpoint. An authenticated caller lacking the required scope is rejected by the endpoint's declared requirement.

401 and 403 stay distinct, and the distinction is asserted rather than assumed: unauthenticated is not the same answer as unauthorized, and collapsing them makes a permissions bug look like a login bug.

## Enforcement: a build error, not a convention

An endpoint must declare its authorization. A new analyzer rule — **SK0009** — fails the build when an endpoint type declares neither a scope requirement nor explicit anonymity.

The reasoning is ADR-0027's own, applied to a worse failure mode. SK0003 exists because "an endpoint an author forgot to version does not fail loudly, it just ships unversioned." An endpoint an author forgets to protect ships **open**, which is strictly worse than shipping unversioned, and deserves at least the same enforcement.

The rule's honest limit, recorded rather than glossed: it can check that a declaration exists, never that it is the *right* one. A wrong scope or a careless anonymous declaration is review's job, exactly as ADR-0027 already accepts for the actor and wire-versus-domain rules. Pipeline default-deny sits underneath so that even a rule failure leaves endpoints closed rather than open.

## Tenancy

`TenantId` is added to the entity, command, transition-record and definition row shapes on both providers. Its value comes from the token's `organization` claim, and a validated token without one is rejected: a request that cannot name its tenant must fail loudly rather than fall back to a default, because the fallback is the bug.

**Enforcement lives inside the scoped persistence adapters.** Each adapter takes a scoped `ITenantContext` and applies its tenant to every read and write internally, so there is no unfiltered method for a call site to reach. The context is the single place a tenant enters the data path, and it is populated differently depending on where the work came from -- from the validated token on a request, and from the work itself on a background path, as described below. That indirection is the point: the adapter never asks *how* the tenant was established, so one enforcement path serves both. This is deliberately not EF's global query filters: those exist only on the Postgres side, have no Mongo counterpart, and `IgnoreQueryFilters()` is a dial. A guarantee on one provider and a convention on the other is the asymmetry that let ADR-0032's defect live for the engine's whole life.

It is also deliberately not an explicit tenant parameter on every port method. `IEntityStore` and `IEntityQuery` live in `Shokunin.Statecharts.Runtime`, and the engine is provider- and framework-agnostic by design; pushing a service-level tenancy concern into a reusable library would break that, and a required parameter only stops you forgetting it, not passing the wrong one.

**Background paths resolve the tenant from the work, never from ambient identity.** `ActivitySweep`, the escalation timer and bridge pair, and `ActivityLifecycleSubscriber` all run on background threads with no HTTP context and therefore no request principal. They resolve the tenant from the entity being acted on, and from workflow instance data where a workflow carries it — the same pattern the domain pin and `PostWriteSeq` already use. A tenancy design that only works on the request path would leave every background path either unfiltered or broken.

## The command-id leak

Command id uniqueness becomes `(tenant, commandId)` rather than global.

That closes both halves of the recorded defect: a guessed id belonging to another tenant is not found rather than disclosed, and a squatted id can only conflict within the tenant that squatted it.

**What it does not close, stated plainly:** within a tenant, one caller can still read another caller's command by id. Under tenant-only isolation that is a deliberate position rather than an oversight. Closing it would need per-principal ownership, which was considered and deferred — see "Deliberately excluded".

## Local development

`docker-compose.yml` runs Keycloak 26.4 alongside the existing dev Postgres, in dev mode with an embedded database, importing its realm from `tools/keycloak/` on every start. Realm state deliberately does not survive a `docker compose down -v`, which is why the realm is a file rather than console configuration.

Three facts here were established by running it rather than assumed, because each was a plausible thing to get wrong:

- The feature flag is `KC_FEATURES: organization`, **singular**. `organizations` is rejected and the container exits with code 2.
- Keycloak 26 renamed the bootstrap admin variables to `KC_BOOTSTRAP_ADMIN_USERNAME` / `KC_BOOTSTRAP_ADMIN_PASSWORD`.
- `--import-realm` against an empty directory is fine; it logs the import and carries on.

The realm export itself lands with the implementation rather than this design, since it needs a client per principal kind, an organization, and the protocol mapper that puts `organization` on the token -- all of which are worth writing against a running instance rather than from memory.

## Migration

Existing rows carry no tenant. They are backfilled to a single default tenant, on both providers, as part of the schema change.

Per CLAUDE.md this means a migration in each owning provider assembly rather than an `OnModelCreating` edit, a Mongo index change for the new `(tenant, commandId)` uniqueness, and an `EfModelDriftGate` fact for any context whose indexes or constraints change — index and unique-constraint drift is otherwise completely silent.

The Mongo uniqueness change deserves particular care: `MongoEntityStore.Create`'s duplicate detection already depends on an explicit unique index rather than on `_id`, and the commands collection acquires the same dependency.

## Testing

- **Cross-tenant isolation** as a fact in the existing `EntityStoreContractTests` and `EntityQueryContractTests`, so it runs against Postgres, Mongo and in-memory alike. A read issued under tenant A must not return tenant B's row, on every provider.
- **Every endpoint requires authorization**, asserted by a test that enumerates registered endpoints, independent of the analyzer — a rule and a test that agree are worth more than either alone, and the test catches an analyzer that is wrong rather than merely absent.
- **401 and 403 are distinguishable** for the same route.
- **The command leak is closed**: the same command id under two tenants does not conflict, and neither discloses the other.
- **Background paths stay tenant-correct**: an activity sweep and an escalation timeout act on the right entity's tenant with no ambient principal present. This is the property an ambient-only design would have broken, so it is asserted rather than assumed.
- **SK0009 fires** on an endpoint declaring no authorization, watched failing before the rule is trusted, in the existing `Shokunin.Analyzers.Tests` shape.
- **Tokens come from a real Keycloak** via Testcontainers, not a self-signed test key. That proves the parts a hand-minted token would paper over: the actual claim names, the space-delimited `scope` format, the `organization` claim's shape, and issuer and signing-key discovery.
- **The Keycloak container is scoped to the test assembly, not to a class.** Measured boot to OIDC-discovery-ready is roughly 27 seconds; `Shokunin.IntegrationTests` already runs 5m46s on a 2-core runner, so a per-class fixture in the `PostgresFixture` mould would multiply that cost by the number of classes. This is the one place this slice's testing deliberately departs from the repository's existing per-class fixture pattern, and the reason is arithmetic rather than taste.
- The OpenAPI dump and TypeScript client regenerate; CI's `codegen-drift` job fails the PR otherwise.

## Deliberately excluded

- **No user management and no token issuance.** Shokunin validates tokens and owns no credentials.
- **No per-principal ownership within a tenant.** Deferred, and the residual command-read exposure above is its stated cost. Adding it later is a column and a filter on top of this shape rather than a redesign.
- **No cross-tenant administrative surface.** A platform-admin view of all tenants is a separate decision with its own threat model.
- **No API keys or mTLS.** One authentication path; a second is a second thing to get right.
- **No change to guards, routing, or the statechart engine's agnosticism.**

## Open questions

- Should `TenantId` be a typed value rather than a string, given `ResourceId.Validate` already exists for entity, command and definition ids? **Deferred to the implementation plan deliberately, and it is that plan's call to make rather than a question to escalate.** The argument for a typed value is weaker here than the existing precedent suggests: the tenant has exactly one source, a validated token claim resolved once into `ITenantContext` and applied inside the adapters, so there is close to one assignment site for a type to protect. The dangerous mistake is no filter at all, which no type can catch and which the adapter-level enforcement already covers. Note also that a Keycloak organization identifier is not necessarily shaped like a `ResourceId`, so reusing that validator may be wrong rather than convenient.
- Does the `organization` claim name stay hardcoded or become configuration? Hardcoding matches the decision to commit to Keycloak; configuring it hedges against an IdP change that is not currently planned. Committing, with the claim name in one named constant, is the current position.
- Adding a Keycloak container to CI lengthens the integration job. If that proves painful, the fallback is a hermetic signing key for the bulk of the suite plus one real-Keycloak smoke test — deliberately recorded as a retreat position rather than adopted up front.
