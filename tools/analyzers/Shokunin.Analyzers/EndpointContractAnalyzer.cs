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
    private const string BaseEndpointMetadataName = "FastEndpoints.BaseEndpoint";

    /// <summary>A route must begin with a version segment: "/v1/", "/v12/". Anchored, so a version
    /// appearing anywhere else in the path does not satisfy it.</summary>
    private static readonly Regex VersionSegment = new(@"^/v[0-9]+/", RegexOptions.Compiled);

    /// <summary>The FastEndpoints route-declaring methods. Matched by name anywhere in the endpoint's
    /// type declaration or any base type declared in this compilation, not only inside a method named
    /// Configure: a route declared in a shared abstract base, or reached through a sibling method that
    /// Configure delegates to, ships exactly as one declared directly in Configure does.
    ///
    /// The name is a filter, not the decision. A domain port is free to call a member Get, and one did:
    /// matching on the name alone made IDefinitionStore.Get(id, version, ct) look like a route with
    /// three unversioned arguments. The receiver is checked too — see IsRouteDeclaration.</summary>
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
        var baseEndpoint = context.Compilation.GetTypeByMetadataName(BaseEndpointMetadataName);

        // Shared across concurrent symbol callbacks (EnableConcurrentExecution is on), so this is a
        // boxed int mutated with Interlocked rather than a bool field.
        var sawEndpoint = new StrongBox<int>(0);

        context.RegisterSymbolAction(
            symbolContext => InspectType(
                symbolContext, endpointInterface, resultEndpoint, baseEndpoint, sawEndpoint),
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
        INamedTypeSymbol? baseEndpoint,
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

        InspectRoutes(context, type, baseEndpoint);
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
    private static void InspectRoutes(
        SymbolAnalysisContext context, INamedTypeSymbol type, INamedTypeSymbol? baseEndpoint)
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
                    InspectDeclaration(context, declaration, baseEndpoint);
                }
            }
        }
    }

    private static void InspectDeclaration(
        SymbolAnalysisContext context, TypeDeclarationSyntax declaration, INamedTypeSymbol? baseEndpoint)
    {
        // Resolved lazily and reused: a semantic model is only needed once a name matches, and most
        // endpoint declarations contain calls that never do.
        SemanticModel? semanticModel = null;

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

            // RS1030 warns that a diagnostic analyzer should not build its own semantic model, because
            // the model it builds is not the one the compiler caches. A symbol action is handed no
            // model, and this rule deliberately scans base-type declarations that belong to OTHER
            // symbols, so there is no alternative that preserves reporting through each concrete
            // descendant: a RegisterSymbolStartAction on the abstract base CAN reach these declarations,
            // but it reports once per base rather than once per descendant, which is a different
            // diagnostic multiplicity than this rule is written to produce. The model is built at most
            // once per declaration and only after a name has already matched.
#pragma warning disable RS1030
            semanticModel ??= context.Compilation.GetSemanticModel(declaration.SyntaxTree);
#pragma warning restore RS1030
            if (!IsRouteDeclaration(semanticModel, invocation, baseEndpoint, context.CancellationToken))
            {
                continue;
            }

            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                ReportIfNotVersionedLiteral(context, argument, methodName);
            }
        }
    }

    /// <summary>
    /// True when the invocation really is one of FastEndpoints' route-declaring methods, rather than
    /// a same-named member of something else the endpoint happens to hold — a domain port with a Get
    /// on it is the case that forced this check to exist.
    ///
    /// An invocation that resolves to nothing at all is NOT treated as a route. The rule's "a route
    /// that cannot be verified is failed, not passed" philosophy governs the CONTENT of a route
    /// argument once the call is known to be a route; extending it to an unresolved symbol would
    /// resurrect the same false positive for every call site whose reference failed to load, and the
    /// compiler already errors on code that does not bind, so nothing would be caught that is not
    /// caught already. Overload resolution that fails with candidates still counts as a route: the
    /// candidates say which member was meant.
    ///
    /// When BaseEndpoint itself cannot be resolved the check has nothing to check against, so the
    /// name-only match stands. Failing closed there matches SK0002's stance: a rule that goes quiet
    /// because it lost its bearings is paperwork.
    /// </summary>
    private static bool IsRouteDeclaration(
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation,
        INamedTypeSymbol? baseEndpoint,
        CancellationToken cancellationToken)
    {
        if (baseEndpoint is null)
        {
            return true;
        }

        var info = semanticModel.GetSymbolInfo(invocation, cancellationToken);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol is null)
        {
            return false;
        }

        for (var current = symbol.ContainingType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseEndpoint))
            {
                return true;
            }
        }

        return false;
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
