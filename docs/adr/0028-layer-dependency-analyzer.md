# 28. Layer dependency analyzer

Status: accepted

## Context

`docs/adr/0027-request-pipeline.md` shipped `SK0001`-`SK0003`, the endpoint contract analyzer, and named a gap in its own "Enforced by" section: nothing in the codebase machine-checks the inward-only layering the Workflows module's `Domain/`, `Infrastructure/`, and `Transport/` folders already imply by convention.

That gap is not hypothetical. A `Domain` type reaching into `Infrastructure` (an HTTP client, a launcher, anything with I/O) compiles today with no signal at all, and the only thing standing between that and merged code is a reviewer noticing a `using` directive in a diff. Review forgets; a compiler error does not.

dotnet-jig, the template this owner follows for every .NET service, already carries this analyzer (`Jig.Analyzers.LayerDependencyAnalyzer`, `DR0001`-`DR0004`, `ArchLayers.txt`). This ADR ports the intra-module three of those four rules to this repo, in this repo's own rule numbering and voice, and records why the fourth is deliberately not ported yet.

As of this ADR, the Workflows module has zero layer violations: `Domain` references nothing, `Infrastructure` references `Domain` (the allowed inward direction), and `Transport` references only `Shokunin.SharedKernel` and `Shokunin.Web`. The analyzer lands green against the current tree, not as a promise to keep but as a fact verified before merge — see "Enforced by" below for the exact command that proves it.

## Decision

**`SK0004` fails the build when a type in one layer namespace references a type in a layer the map forbids.** The map lives in `tools/analyzers/Shokunin.Analyzers/ArchLayers.txt`:

```
*.Domain          -> *.Application
*.Domain          -> *.Transport
*.Domain          -> *.Infrastructure
*.Application     -> *.Transport
*.Application     -> *.Infrastructure
*.Transport       -> *.Infrastructure
```

Every pattern is wildcarded on the layer segment (`*.Domain`, not `Shokunin.Modules.Workflows.Domain`), so one map covers every module a host ever grows without an edit to this file. Only a reference to a type declared in the same compilation's own assembly is checked — `Domain`, `Infrastructure`, and `Transport` are folders inside one project (`Shokunin.Modules.Workflows.csproj`) today, all sharing one assembly, so assembly-identity is the correct and sufficient gate: it lets the rule see every intra-module reference while staying silent on a reference to a NuGet package, the BCL, or workflow-core, none of which this map has an opinion about.

**The `*.Application` rules ship even though no module has an `Application` layer yet.** The map states the intended layering, not only the layering that happens to exist this week; a rule that matches nothing today costs nothing to carry and is already correct the moment a module grows that folder. Waiting to add the rule until the folder exists just moves the risk window to exactly the week a fresh `Application` layer has no analyzer covering it yet.

**`SK0005` fails the build (compilation-end) when `ArchLayers.txt` is empty or cannot be found**, and **`SK0006` fails the build (one diagnostic per bad line, compilation-end) when a line does not parse as `<from> -> <to>`.** Both exist for the same reason `SK0002` does: a check that reports success because its own configuration vanished is paperwork, not a gate. Deleting `ArchLayers.txt` is neither a `Write` nor an `Edit` — `rm`, a bad merge, a careless `git clean` all bypass any PostToolUse hook that only watches file-edit tool calls — so the analyzer itself is the only thing positioned to notice. `SK0006` exists separately from `SK0005` because a single malformed line must not hide behind the other, well-formed lines: if a typo silently dropped one rule while `rules.Length > 0` kept `SK0005` quiet, the ruleset would look intact and enforce less than it claims to.

**No cross-module rule ships in this ADR.** jig's `DR0004` forbids a module from referencing another module except through its `.Contracts` assembly. This repo has exactly one module (`Shokunin.Modules.Workflows`) and no `.Contracts` assembly exists anywhere in the solution, so a `DR0004`-shaped rule here could never fire — there is no second module to violate it against. A rule that structurally cannot fail teaches people the whole ruleset is decorative, which is a worse outcome than the gap it would have closed. `service/src/Shokunin.Host/ModuleDiscovery.cs` already excludes any assembly named `*.Contracts` from module registration (`!l.Name.EndsWith(".Contracts", ...)`), which is the convention anticipated, not yet built on. **The trigger for adding the cross-module rule is module number two**: the day a second `Shokunin.Modules.*` assembly is added to the solution, this ADR's gap becomes real and the rule should land alongside it, not after.

**Jurisdiction is `service/src/` only, wired through `service/src/Directory.Build.props`, matching `SK0001`-`SK0003`'s scoping.** The engine libraries under `engine/src/` (`Definition/`, `Durable/`, `Runtime/`) are deliberately out of reach. That is not an oversight left for later — the engine's folder shape encodes a different architectural idea (a runtime pipeline, not a layered module), and forcing `Domain`/`Infrastructure`/`Transport` vocabulary onto it would either misname engine folders to satisfy an analyzer that has nothing to say about their actual shape, or produce false violations against a design this analyzer was never meant to judge. "Different" here means different on purpose, not different because nobody got to it.

**Note, 2026-08-23 (ADR-0030):** the analyzer assembly is now attached to `engine/src` as well, through `engine/src/Directory.Build.props`, because `SK0007` is a rule about persistence adapters and every persistence adapter lives in the engine. The reasoning above is unchanged and still holds: it is an argument against imposing the *layer vocabulary* on the engine, not against analyzing engine code, and `SK0004` remains inert there because no engine namespace carries a layer segment. What changed is that `ArchLayers.txt` is now supplied to engine projects too, so a future rule added to the map reaches further than `service/src`.

**Note, 2026-08-23 (ADR-0031, definition catalog):** the stated trigger fired. `Shokunin.Modules.Definitions` is module number two, and `SK0008` (`CrossModuleReferenceAnalyzer`, `tools/analyzers/Shokunin.Analyzers/CrossModuleReferenceAnalyzer.cs`) landed in the same slice that added it, exactly as "the day a second `Shokunin.Modules.*` assembly is added to the solution, this ADR's gap becomes real and the rule should land alongside it, not after" said it would. `SK0008` is compiled logic in `ModuleIdentity.cs`, not an `ArchLayers.txt` line, because module identity — the first segment after `Shokunin.Modules.` — is a naming fact about assembly names, not a configurable relationship between named layers the way `SK0004`'s map is; there is nothing for a text file to say about it that the string logic does not already decide. `ArchLayers.txt` itself needed no rule-line change to cover the second module: its patterns were already wildcarded on the layer segment (`*.Domain -> *.Transport`, not `Shokunin.Modules.Workflows.Domain -> ...`) specifically so that "one map covers every module a host ever grows without an edit" would hold, and this slice is the first one with a second module to test that claim against. It held.

## Consequences

`SK0004` is a compiler error, not a convention, for the same reason `SK0001`/`SK0003` are: whether a namespace's type references another namespace's type is decidable from syntax and symbols alone, with no hand-maintained list to fall out of date. Unlike the endpoint contract's wire-versus-domain rule (ADR-0027), which an analyzer cannot decide without a second copy of the type system, layer membership is read directly off `ContainingNamespace` — nothing to maintain, nothing to rot.

The map lives in a plain text file rather than analyzer configuration (`.editorconfig`, MSBuild properties) so it reads as data, not code, and so `SK0005`/`SK0006` have something concrete to guard: a `.editorconfig` severity override could silence the rule outright, but a missing or malformed `ArchLayers.txt` cannot silently pass — it fails loudly instead.

All three diagnostics carry `WellKnownDiagnosticTags.NotConfigurable`. `SK0005` and `SK0006` additionally carry `WellKnownDiagnosticTags.CompilationEnd`, because both are properties of the whole ruleset rather than of any single syntax node — the same tagging `SK0002` already uses for the identical reason.

Changing `ArchLayers.txt` is a law change and is reviewed as one, exactly like changing this ADR would be. The file's own header comment says so, so the warning travels with the file rather than living only here.

## Enforced by

`SK0004` (`LayerViolation`, `tools/analyzers/Shokunin.Analyzers/LayerDependencyAnalyzer.cs`) fails the build when a type declared in the compiling assembly references another type declared in the same assembly whose namespace the map forbids reaching. Proven by `Sk0004Tests` (`tools/analyzers/Shokunin.Analyzers.Tests/Sk0004Tests.cs`): a forbidden outward reference (`Domain` to `Infrastructure`) reports, an allowed inward reference (`Infrastructure` to `Domain`) does not, a same-layer reference does not, and a reference to a type outside the compiling assembly (a BCL type standing in for "another assembly's internals") does not.

`SK0005` (`EmptyRuleset`, same file) and `SK0006` (`MalformedRule`, same file) are proven by `Sk0005Sk0006Tests` (`tools/analyzers/Shokunin.Analyzers.Tests/Sk0005Sk0006Tests.cs`): a missing ruleset file reports `SK0005`, an empty or comments-only ruleset reports `SK0005`, a malformed line reports `SK0006` once per bad line, and a ruleset with one malformed line alongside one valid line reports `SK0006` for the bad line while the valid line still enforces `SK0004` against a real violation in the same compilation.

The test harness (`tools/analyzers/Shokunin.Analyzers.Tests/AnalyzerTestHarness.cs`) gained a `VerifyLayers` overload that supplies `ArchLayers.txt` through `CSharpAnalyzerTest`'s `TestState.AdditionalFiles`, the same channel `AnalyzerOptions.AdditionalFiles` surfaces the real file through at compile time — the test exercises the actual file-name lookup `LayerDependencyAnalyzer.ReadRuleset` performs, not a shortcut around it.

The deliberate-violation proof: temporarily adding a field of type `Shokunin.Modules.Workflows.Infrastructure.Kata.IKataLauncher` to `TriageDecision.cs` (under `Domain/`) and running `dotnet build service/src/Shokunin.Modules.Workflows -maxcpucount:1` reported `error SK0004: '*.Domain' must not depend on '*.Infrastructure': the type 'IKataLauncher' lives there`, and reverting the field returned the build to zero errors and zero `SK0004` diagnostics. A gate that has not been watched to fail is a gate nobody has actually verified.

All three diagnostics carry `WellKnownDiagnosticTags.NotConfigurable`, matching `SK0001`-`SK0003`, so `.editorconfig`, `NoWarn`, and `#pragma` cannot silence any of them.

## Open edges

**The cross-module rule (`DR0004`'s equivalent) is not built.** See "No cross-module rule ships in this ADR" above. It has no rule id reserved because reserving one now would only invite a numbering mismatch against whatever the eventual implementation actually needs. (An earlier version of this line named `SK0007` as the next free id, which it no longer is: `SK0007` was taken by `docs/adr/0030-domain-minted-identity.md`, and the next free id is now `SK0008`. That is the mismatch this paragraph declined to reserve against, arriving exactly as predicted.)

**A reference reached only through a `using` directive, with the referenced type never actually named in an expression or field/parameter type, does not trigger `SK0004`.** The analyzer inspects `IdentifierName`, `GenericName`, and `QualifiedName` syntax nodes that resolve to a type symbol; a bare `using Shokunin.Modules.Workflows.Infrastructure.Kata;` with no member of that namespace ever referenced resolves to a namespace symbol, not a type, and reports nothing. This matches `SK0001`-`SK0003`'s general posture of checking what a compilation actually depends on rather than what it merely imports, and is not considered a gap: an unused `using` with no consequence has no dependency for the map to be right or wrong about.

**Same false-positive/false-negative shape as jig's `LayerRule.Matches`.** The wildcard match does not exclude a third-party namespace that happens to share a layer-shaped segment name by pattern alone; it relies on the caller's assembly-identity gate (only symbols in the compiling assembly are inspected) to keep third parties out. No such collision exists in this codebase today. If one appears — a first-party namespace segment named `Infrastructure` that is not a layer in the sense this map means — the fix is a narrower pattern in `ArchLayers.txt`, not a change to the matching algorithm.
