# tools

Two independent pieces: a Roslyn analyzer that enforces part of the request-pipeline contract at compile time, and a codegen pipeline that turns the running service's OpenAPI document into a committed TypeScript client.

## The analyzer

`tools/analyzers/Shokunin.Analyzers` runs against every project under `service/src/Shokunin.Modules.*` — wired in via `service/src/Directory.Build.props`, which attaches it as an `Analyzer`-only `ProjectReference` scoped to that directory, deliberately not at the repository root (the engine libraries under `engine/src/` have a different, intentional shape — `Definition/`, `Durable/`, `Runtime/`, not layered `Domain`/`Application`/`Transport`/`Infrastructure` folders — and nothing either analyzer says applies to them).

### The endpoint contract (`EndpointContractAnalyzer.cs`)

- **`SK0001`** — a concrete class in a module assembly that implements FastEndpoints' `IEndpoint` must derive from `ResultEndpoint<TRequest, TResponse>`. Catches an endpoint that would invent its own status-code handling instead of going through the one place `ErrorKind` becomes an HTTP status.
- **`SK0002`** — compilation-end liveness check: fires when a module assembly declares at least one endpoint but `Shokunin.Web.ResultEndpoint` could not be resolved as a symbol. Without this, a broken reference to `Shokunin.Web` would make `SK0001` silently check nothing and report a clean pass — a check that passes by finding nothing is paperwork, not a gate.
- **`SK0003`** — every route argument in an endpoint's `Configure()` must be a string literal beginning with `/v{digits}/`. A non-literal route argument reports too: the rule cannot verify it, and treats unverifiable as failed rather than passed, so nothing sneaks past by being too dynamic to check.

### The layer dependency map (`LayerDependencyAnalyzer.cs`, `ArchLayers.txt`)

- **`SK0004`** — a type in one layer namespace (`Domain`, `Application`, `Transport`, `Infrastructure`) must not reference a type in a layer `ArchLayers.txt` forbids reaching. The map is wildcarded on the layer segment, so it covers every module without naming one. **Editing `ArchLayers.txt` is a law change and is reviewed as one** — see the file's own header comment and `docs/adr/0028-layer-dependency-analyzer.md`.
- **`SK0005`** — compilation-end liveness check: fires when `ArchLayers.txt` is empty or could not be found, so `SK0004` would otherwise report a clean pass by checking nothing.
- **`SK0006`** — compilation-end check, one diagnostic per bad line: fires when a non-blank, non-comment line in `ArchLayers.txt` does not parse as `<from> -> <to>`. A malformed line still lets every other valid line in the file keep enforcing.

All six carry `WellKnownDiagnosticTags.NotConfigurable` — no `.editorconfig` severity override, `NoWarn`, or `#pragma` can turn them off. A rule a team can quietly disable is a convention, not a gate, and the entire point of moving these off code review is that review forgets.

Run the analyzer's own tests with:

```
dotnet test tools/analyzers/Shokunin.Analyzers.Tests -maxcpucount:1
```

25 tests across `Sk0001Tests.cs`, `Sk0002Tests.cs`, `Sk0003Tests.cs`, `Sk0004Tests.cs`, and `Sk0005Sk0006Tests.cs`, driving the analyzers over in-memory source via `Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit`.

If you bump `Microsoft.CodeAnalysis.CSharp`, check `Directory.Packages.props`'s pin on `Microsoft.CodeAnalysis.CSharp.Workspaces`: the testing package (`Microsoft.CodeAnalysis.CSharp.Analyzer.Testing.XUnit` 1.1.2) hard-pins `Workspaces` at a transitive `1.0.1`, which collides with a modern direct analyzer reference as `CS1705`. `Directory.Packages.props` pins `Workspaces` directly at the same version as `Microsoft.CodeAnalysis.CSharp` to force NuGet to resolve the newer one everywhere in the test project; keep both pins moving together.

## The codegen pipeline

`bun run codegen` runs `tools/codegen/dump-spec.ts`, which builds and boots the real `Shokunin.Host`, pulls `/swagger/v1/swagger.json`, and writes it to `tools/codegen/openapi.json`; then `@openapi-codegen/cli` (configured in `openapi-codegen.config.ts`) turns that spec into `clients/typescript/`. Both outputs are committed.

**Requires a live Postgres**, because `Program.cs` reads `Workflows:ConnectionString` and calls `EnsureCreated()` before `builder.Build()` — the host cannot boot at all without a reachable database, so the spec cannot be dumped without one either. Run `docker compose up -d` first; CI's `codegen-drift` job supplies a `postgres` service container instead.

```
docker compose up -d
bun run codegen
```

`dump-spec.ts` writes the spec with a fixed two-space indent and a trailing newline specifically so the committed file is byte-stable across runs on unchanged input — a non-deterministic generator (unstable key order, timestamp-flavored output, anything that differs run to run with nothing else changed) would make the CI drift gate flake, failing pull requests that changed nothing about the API. If you ever touch the generator, preserve that determinism; a diff that shows up only sometimes is worse than a diff that never shows up, because it erodes trust in the gate.

CI's `codegen-drift` job regenerates both files from a fresh boot and runs `git diff --exit-code tools/codegen/openapi.json clients/typescript` — any wire-shape change that was not regenerated and committed fails the pull request there.

The generated client's `baseUrl` (`clients/typescript/shokuninFetcher.ts`) is hard-coded to `http://localhost:5199`, taken verbatim from `openapi.json`'s `servers` entry — the codegen machine's own boot URL, not a real host address. It is the same value on every run, so the drift gate is unaffected, but a consumer of the generated client must override it before pointing at any other environment.

## Known hazards worth knowing before you touch either

`UseArtifactsOutput` (set in the root `Directory.Build.props`) roots `ArtifactsPath` at the nearest `Directory.Build.props` file found walking up from each project — not necessarily the root one. Adding a `Directory.Build.props` under `service/src` (for the analyzer wiring above) silently re-rooted every service project's build output to `service/src/artifacts/` until the root props pinned `ArtifactsPath` to an absolute path anchored at its own directory. That pin is load-bearing — `dump-spec.ts` locates the built host at `artifacts/bin/Shokunin.Host/release/Shokunin.Host.dll` and depends on it staying put.

MSBuild does not chain `Directory.Build.props` files — it imports only the nearest one walking up from a project and stops there. `service/src/Directory.Build.props` explicitly imports the root one for exactly this reason; a future nested props file needs the same explicit import or every project under it silently loses `TargetFramework`, `Nullable`, `ImplicitUsings`, and everything else the root file sets.

A literal `--` inside an XML comment is invalid XML, and it is easy to write by accident in a comment describing command-line flags. It broke a `Directory.Build.props` import, `dotnet sln add`, and a solution-wide restore (`NETSDK1013`) on this branch, three separate times. Never write `--` in a `.csproj` or `.props` comment — spell it out (`double dash`) or use a different separator.
