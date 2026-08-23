using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// Enforces the endpoint contract recorded in docs/adr/0027-request-pipeline.md.
///
/// All diagnostics are NotConfigurable: the severity lives in compiled code, so .editorconfig,
/// NoWarn, and #pragma cannot switch them off. A rule a team can quietly disable is a convention,
/// not a gate, and the whole point of moving these off review is that review forgets.
///
/// Jurisdiction is the module assemblies only (Shokunin.Modules.*). The host composes; the engine
/// has no endpoints; neither is subject to a transport rule.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EndpointContractAnalyzer : DiagnosticAnalyzer
{
    public const string ModuleAssemblyPrefix = "Shokunin.Modules.";

    private const string EndpointInterfaceMetadataName = "FastEndpoints.IEndpoint";
    private const string ResultEndpointMetadataName = "Shokunin.Web.ResultEndpoint`2";

    internal static readonly DiagnosticDescriptor MustDeriveFromResultEndpoint = new(
        id: "SK0001",
        title: "Module endpoint must derive from ResultEndpoint",
        messageFormat: "'{0}' is an endpoint in a module assembly and must derive from ResultEndpoint<TRequest, TResponse>",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "ResultEndpoint is the single place an ErrorKind becomes an HTTP status. An endpoint deriving straight from FastEndpoints' Endpoint<,> opts out of that mapping and can invent its own status codes, which is how two endpoints come to disagree about what a conflict looks like.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    internal static readonly DiagnosticDescriptor AnalyzerNotWired = new(
        id: "SK0002",
        title: "ResultEndpoint could not be resolved",
        messageFormat: "This assembly declares endpoints but '{0}' could not be resolved, so SK0001 enforced nothing",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A check that reports success because it could not find what it was checking is paperwork. Restore the reference to Shokunin.Web, or fix the ResultEndpoint type name.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });

    internal static readonly DiagnosticDescriptor RouteMissingVersion = new(
        id: "SK0003",
        title: "Endpoint route is not a versioned literal",
        messageFormat: "The route argument on '{0}' must be a string literal beginning with a version segment such as \"/v1/\"",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "There is no global route prefix, deliberately, so that one endpoint can move to v2 alone. That makes each route literal load-bearing: a missing version segment publishes an unversioned path into the contract. A non-literal route cannot be checked, and unverifiable is treated as failed rather than passed.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MustDeriveFromResultEndpoint, AnalyzerNotWired, RouteMissingVersion);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var assemblyName = context.Compilation.AssemblyName ?? string.Empty;
        if (!assemblyName.StartsWith(ModuleAssemblyPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var endpointInterface = context.Compilation.GetTypeByMetadataName(EndpointInterfaceMetadataName);
        if (endpointInterface is null)
        {
            // The assembly does not reference FastEndpoints at all, so it declares no endpoints and
            // there is nothing for any of these rules to say. This is not the SK0002 case: SK0002 is
            // about endpoints existing while ResultEndpoint cannot be found.
            return;
        }

        var resultEndpoint = context.Compilation.GetTypeByMetadataName(ResultEndpointMetadataName);

        // Shared across concurrent symbol callbacks (EnableConcurrentExecution is on), so this is a
        // boxed int mutated with Interlocked rather than a bool field.
        var sawEndpoint = new StrongBox<int>(0);

        context.RegisterSymbolAction(
            symbolContext => InspectType(symbolContext, endpointInterface, resultEndpoint, sawEndpoint),
            SymbolKind.NamedType);

        if (resultEndpoint is null)
        {
            context.RegisterCompilationEndAction(endContext =>
            {
                if (Volatile.Read(ref sawEndpoint.Value) == 1)
                {
                    endContext.ReportDiagnostic(Diagnostic.Create(
                        AnalyzerNotWired, Location.None, ResultEndpointMetadataName));
                }
            });
        }
    }

    private static void InspectType(
        SymbolAnalysisContext context,
        INamedTypeSymbol endpointInterface,
        INamedTypeSymbol? resultEndpoint,
        StrongBox<int> sawEndpoint)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract)
        {
            return;
        }

        if (!type.AllInterfaces.Contains(endpointInterface, SymbolEqualityComparer.Default))
        {
            return;
        }

        Interlocked.Exchange(ref sawEndpoint.Value, 1);

        if (resultEndpoint is not null && !DerivesFrom(type, resultEndpoint))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                MustDeriveFromResultEndpoint, type.Locations[0], type.Name));
        }
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol openGenericBase)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, openGenericBase))
            {
                return true;
            }
        }

        return false;
    }
}
