# Skills

Three Claude Code skills for working in this repository: `create-endpoint`, `create-domain-service`, `create-infrastructure`.

They exist to make the repeated, repo-specific shape of a change — a new HTTP endpoint, a new persistence port, a new workflow step — cheap to get right on the first try, instead of rediscovered from scratch or copied from the nearest example with its mistakes intact.

## Where they came from

All three were originally copied byte-for-byte from a sibling project, dotnet-jig, and committed to neither repository's history here until now. Until this rewrite they pointed at jig's ADR numbers (`0002`, `0003`, `0004`, `0005`), jig's directory layout (`src/Modules/<Module>/Jig.Modules.<Module>/`), and jig's conventions (`Policies("...")` on every endpoint by default, an `IRepository<T>`-shaped port). None of that is true of Shokunin. A skill that describes the wrong repository with confidence is worse than no skill: it teaches the wrong pattern with the same authority as a correct one, and a reader has no signal to doubt it.

This rewrite makes them describe Shokunin: `docs/adr/0027-request-pipeline.md`, `docs/adr/0021-persistence-provider-adapters-one-store.md`, `docs/adr/0026-di-primary-step-construction.md`, and the actual worked examples under `service/src/`.

## The standing obligation

When ADR-0027 changes, `create-endpoint` changes with it. The same holds for `create-domain-service` and ADR-0021, and for `create-infrastructure` and ADR-0026. A skill is a second copy of the decision the ADR already records, and a second copy that stops being updated is not neutral — it actively misleads the next person who trusts it.

Nothing enforces this. There is no test, no analyzer, no CI check that a skill file's claims still match the code it describes. That is an honest gap, not an oversight to be closed later with more tooling — a skill's job is to be read by a human or an agent before acting, and the check that it is still accurate is the same review discipline that catches drift in any other piece of documentation. Treat a stale skill as a bug report on itself: if you notice one, fix it in the same change that made it stale, not in a follow-up.
