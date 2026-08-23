using System;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

    /// <summary>A route must begin with a version segment: "/v1/", "/v12/". Anchored, so a version
    /// appearing anywhere else in the path does not satisfy it.</summary>
    private static readonly Regex VersionSegment = new(@"^/v[0-9]+/", RegexOptions.Compiled);

    /// <summary>The FastEndpoints route-declaring methods. Matched by name anywhere in the endpoint's
    /// type declaration or any base type declared in this compilation, not only inside a method named
    /// Configure: a route declared in a shared abstract base, or reached through a sibling method that
    /// Configure delegates to, ships exactly as one declared directly in Configure does.</summary>
    private static readonly ImmutableHashSet<string> RouteMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal, "Get", "Post", "Put", "Patch", "Delete", "Routes");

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
        description: "There is no global route prefix, deliberately, so that one endpoint can move to v2 alone. That makes each route literal load-bearing: a missing version segment publishes an unversioned path into the contract. A non-literal route cannot be checked, and unverifiable is treated as failed rather than passed. The scan covers the concrete endpoint's whole type declaration and every base type declared in this compilation, not only its Configure method, because a route declared in a shared abstract base or reached through a delegated-to sibling method ships exactly as one written directly in Configure does.",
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

        InspectRoutes(context, type);
    }

    /// <summary>
    /// Scans a concrete endpoint's own type declaration and every base type up the chain that still
    /// has syntax in this compilation, so a route declared on a shared abstract base (which never
    /// gets its own SK0001/SK0003 pass, because InspectType returns early for abstract types) is
    /// still checked through each concrete descendant that inherits it. The walk stops the moment it
    /// reaches a base with no DeclaringSyntaxReferences: that is a framework type (ResultEndpoint,
    /// Endpoint&lt;,&gt;) with nothing further up worth walking into.
    ///
    /// Within each declaration the scan covers every descendant invocation, not only those inside a
    /// method named Configure, so a route reached by delegation (Configure calling a private sibling
    /// method that calls Get/Post/...) is still found.
    /// </summary>
    private static void InspectRoutes(SymbolAnalysisContext context, INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.DeclaringSyntaxReferences.IsEmpty)
            {
                // A framework base (ResultEndpoint, Endpoint<,>, ...) has no syntax in this
                // compilation. Nothing further up the chain would have syntax either, so stop.
                break;
            }

            foreach (var reference in current.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(context.CancellationToken) is TypeDeclarationSyntax declaration)
                {
                    InspectDeclaration(context, declaration);
                }
            }
        }
    }

    private static void InspectDeclaration(SymbolAnalysisContext context, TypeDeclarationSyntax declaration)
    {
        foreach (var invocation in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var methodName = invocation.Expression switch
            {
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                _ => null,
            };

            if (methodName is null || !RouteMethods.Contains(methodName))
            {
                continue;
            }

            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                ReportIfNotVersionedLiteral(context, argument, methodName);
            }
        }
    }

    private static void ReportIfNotVersionedLiteral(
        SymbolAnalysisContext context, ArgumentSyntax argument, string methodName)
    {
        var literal = argument.Expression as LiteralExpressionSyntax;
        var route = literal?.Token.ValueText;

        // A non-literal route cannot be read here, and a rule that waves through what it cannot
        // verify is not a rule. Both cases report; the message tells the author to use a literal.
        if (route is null || !VersionSegment.IsMatch(route))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                RouteMissingVersion, argument.GetLocation(), methodName));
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
