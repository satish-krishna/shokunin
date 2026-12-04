; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SK0001 | Transport | Error | Module endpoint must derive from ResultEndpoint, see EndpointContractAnalyzer
SK0002 | Transport | Error | ResultEndpoint could not be resolved; SK0001 enforced nothing, see EndpointContractAnalyzer
SK0003 | Transport | Error | Endpoint route is not a versioned literal, see EndpointContractAnalyzer
SK0004 | Architecture | Error | Layer dependency violation, see LayerDependencyAnalyzer
SK0005 | Architecture | Error | Architecture ruleset is empty or missing; SK0004 enforced nothing, see LayerDependencyAnalyzer
SK0006 | Architecture | Error | Architecture ruleset line is malformed, see LayerDependencyAnalyzer
SK0007 | Persistence | Error | Identity must be minted by the domain, not assigned by the store, see DomainMintedIdentityAnalyzer
SK0008 | Architecture | Error | Cross-module reference bypasses the Contracts assembly, see CrossModuleReferenceAnalyzer
SK0009 | Transport | Error | Endpoint declares no authorization, see EndpointAuthorizationAnalyzer
SK0010 | Workflows | Error | Concrete SchemaStep subclass must implement IStepMetadata, see StepMetadataAnalyzer
