# Authoring External Shokunin Steps

External systems that author custom Shokunin workflow steps only need a single NuGet package: **`Shokunin.Workflows`**. It has no internal project dependencies and ships `SchemaStep<TInput, TOutput>`, `ShokuninJsonOptions`, `JsonNodeMerge`, `IStepTypeRegistry`, `IStepSchemaProvider`, and `ShokuninDefinitionLoader` so step libraries can both implement and unit-test their steps against the real loader and schema validator.

## Private GitHub Packages NuGet feed

`Shokunin.Workflows` is published to this repository's private GitHub Packages NuGet feed:

```
https://nuget.pkg.github.com/satish-krishna/index.json
```

Because `satish-krishna/shokunin` is a private repository and `Shokunin.Workflows.csproj` declares `<RepositoryUrl>https://github.com/satish-krishna/shokunin</RepositoryUrl>`, the published package automatically inherits private visibility.

### Authenticating from a consumer repo or local workstation

Create a GitHub Personal Access Token (classic) with the `read:packages` scope (or, in GitHub Actions inside an org/repo granted access to this package, use `GITHUB_TOKEN` with `packages: read`). Export it in your shell (never commit a token to `nuget.config`):

```bash
export SHOKUNIN_NUGET_TOKEN="<your-pat-with-read-packages>"
```

Add a `nuget.config` to the consuming repository (or register the source globally with `dotnet nuget add source`):

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="shokunin-github" value="https://nuget.pkg.github.com/satish-krishna/index.json" />
  </packageSources>
  <packageSourceCredentials>
    <shokunin-github>
      <add key="Username" value="satish-krishna" />
      <add key="ClearTextPassword" value="%SHOKUNIN_NUGET_TOKEN%" />
    </shokunin-github>
  </packageSourceCredentials>
</configuration>
```

Then install the package in your step library (`net10.0`):

```bash
dotnet add package Shokunin.Workflows
```

## Authoring a step

Derive from `SchemaStep<TInput, TOutput>`, implement `IStepMetadata` (enforced at compile time by `SK0010` and at host registration), and register the concrete step class in DI plus `IStepTypeRegistry` via `shokunin.AddStep<MyStep>("logical-name")`. Both `SchemaStep` and `StepSchemaProvider` share `ShokuninJsonOptions.Default` (global `camelCase` property naming and strict `camelCase` string-only enums, ADR-0035), so DTOs need no `[JsonPropertyName]` or enum-converter attributes:

```csharp
using System.Threading.Tasks;
using Shokunin.Workflows.Metadata;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;

public record FraudCheckInput(string OrderId, decimal Amount);

public enum FraudDecision { Approve, Reject, Escalate }

public record FraudCheckOutput(FraudDecision Decision, string? Reason);

public sealed class FraudCheckStep : SchemaStep<FraudCheckInput, FraudCheckOutput>, IStepMetadata
{
    public static StepMetadata Metadata { get; } = new(
        DisplayName: "Fraud Check",
        Description: "Evaluates order risk and returns approve, reject, or escalate.",
        Category: "Risk",
        Tags: ["payments", "risk"],
        Version: "1.0.0",
        DefaultOutcomePath: "$.decision");

    protected override Task<FraudCheckOutput> Execute(FraudCheckInput input, IStepExecutionContext ctx)
    {
        var decision = input.Amount > 10_000m ? FraudDecision.Escalate : FraudDecision.Approve;
        return Task.FromResult(new FraudCheckOutput(decision, null));
    }
}
```

## Publishing a new version

Publishing is automated by `.github/workflows/publish-packages.yml` using the repository's built-in `GITHUB_TOKEN` (`packages: write`):

- **Tag release (recommended):** push a SemVer tag matching `v*.*.*` (for example `git tag v0.1.0 && git push origin v0.1.0`). The workflow strips the leading `v`, runs `Shokunin.Workflows.Tests`, packs `Shokunin.Workflows`, and pushes `Shokunin.Workflows.<version>.nupkg` to GitHub Packages.
- **Manual dispatch:** trigger **Actions → publish-packages → Run workflow** and supply a SemVer `version` input (e.g. `0.1.0` or `0.1.0-beta.1`).
