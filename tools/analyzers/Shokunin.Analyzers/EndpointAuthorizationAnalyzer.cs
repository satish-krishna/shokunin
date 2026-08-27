using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// SK0009: an endpoint must declare either a policy or explicit anonymity.
///
/// Every endpoint in this repository already calls exactly one of Policies(...) or
/// AllowAnonymous() inside Configure(). SK0003 exists because an endpoint an author forgot to
/// version ships unversioned; an endpoint an author forgets to protect ships open, which is
/// strictly worse and earns the same enforcement. This is syntax and symbols, not flow analysis
/// -- the line ADR-0027 drew when it declined to analyze the actor rule -- so it can prove a
/// declaration exists, never that it is the correct one. A wrong scope is review's job.
///
/// Jurisdiction is the module assemblies only (Shokunin.Modules.*), matching
/// EndpointContractAnalyzer: the host composes, the engine has no endpoints, and neither is
/// subject to a transport rule.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EndpointAuthorizationAnalyzer : DiagnosticAnalyzer
{
    public const string ModuleAssemblyPrefix = "Shokunin.Modules.";

    private const string EndpointInterfaceMetadataName = "FastEndpoints.IEndpoint";
    private const string BaseEndpointMetadataName = "FastEndpoints.BaseEndpoint";

    /// <summary>The two calls that count as an authorization declaration, matched first by name and
    /// then, once a name matches, by receiver (see IsAuthorizationDeclaration). A name-only match
    /// would silence the rule on a local function named Policies declared inside Configure() itself,
    /// or on an unrelated static helper's same-named method -- the same class of false negative that
    /// SK0003's receiver check exists to close on the other side (there, a false positive; here, a
    /// false negative on the exact failure mode this rule exists to catch). Note this deliberately
    /// does NOT attempt to see whether a matched call is reachable: a guarded call such as
    /// "if (flag) Policies(...)" still satisfies the scan. That is inherent to staying on the
    /// syntax-and-symbols side of the line ADR-0027 drew, not an oversight -- proving reachability
    /// is flow analysis.</summary>
    private static readonly ImmutableHashSet<string> AuthorizationDeclarations =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Policies", "AllowAnonymous");

    internal static readonly DiagnosticDescriptor MissingAuthorization = new(
        id: "SK0009",
        title: "Endpoint declares no authorization",
        messageFormat: "Endpoint '{0}' declares neither a policy nor AllowAnonymous in Configure()",
        category: "Transport",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description:
            "An endpoint an author forgot to version ships unversioned; an endpoint an author "
            + "forgot to protect ships open. Declare Policies(...) or AllowAnonymous() explicitly "
            + "in Configure(). This rule proves a declaration exists, never that it is the correct "
            + "one -- a wrong scope is review's job.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MissingAuthorization);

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
            // there is nothing for this rule to say.
            return;
        }

        var baseEndpoint = context.Compilation.GetTypeByMetadataName(BaseEndpointMetadataName);

        context.RegisterSymbolAction(
            symbolContext => InspectType(symbolContext, endpointInterface, baseEndpoint), SymbolKind.NamedType);
    }

    private static void InspectType(
        SymbolAnalysisContext context, INamedTypeSymbol endpointInterface, INamedTypeSymbol? baseEndpoint)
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

        if (DeclaresAuthorizationAnywhere(context, type, baseEndpoint))
        {
            return;
        }

        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(context.CancellationToken) is ClassDeclarationSyntax declaration)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MissingAuthorization, declaration.Identifier.GetLocation(), type.Name));
            }
        }
    }

    /// <summary>
    /// Scans the concrete endpoint's own type declaration and every base type up the chain that
    /// still has syntax in this compilation, mirroring EndpointContractAnalyzer.InspectRoutes: a
    /// declaration with no method named Configure at all (FastEndpoints' attribute-routing shape --
    /// [HttpGet("/v1/x")] with no Configure() override) previously made this rule silently report
    /// nothing, the exact fail-open asymmetry already closed for local functions one level down
    /// (whole-branch review, Finding 2). Scanning the whole declaration rather than a method literally
    /// named Configure also means a Configure() that only calls a private sibling method which itself
    /// calls Policies(...) is not a false positive: that sibling method is still part of the same type
    /// declaration's descendant nodes. The walk stops the moment it reaches a base with no
    /// DeclaringSyntaxReferences (a framework type with nothing further up worth walking into).
    /// </summary>
    private static bool DeclaresAuthorizationAnywhere(
        SymbolAnalysisContext context, INamedTypeSymbol type, INamedTypeSymbol? baseEndpoint)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.DeclaringSyntaxReferences.IsEmpty)
            {
                break;
            }

            foreach (var reference in current.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(context.CancellationToken) is TypeDeclarationSyntax declaration
                    && DeclaresAuthorization(context, declaration, baseEndpoint))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool DeclaresAuthorization(
        SymbolAnalysisContext context, TypeDeclarationSyntax declaration, INamedTypeSymbol? baseEndpoint)
    {
        // Resolved lazily and reused: a semantic model is only needed once a name matches, and most
        // endpoint declarations contain calls that never do (Get/Post/Description/...).
        SemanticModel? semanticModel = null;

        foreach (var invocation in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = NameOf(invocation.Expression);
            if (name is null || !AuthorizationDeclarations.Contains(name))
            {
                continue;
            }

            // See the comment on InspectDeclaration in EndpointContractAnalyzer for why a symbol
            // action builds its own semantic model here (RS1030): this rule scans a declaration
            // reached through DeclaringSyntaxReferences, so there is no cached model handed to it,
            // and the model is only built once a name has already matched.
#pragma warning disable RS1030
            semanticModel ??= context.Compilation.GetSemanticModel(declaration.SyntaxTree);
#pragma warning restore RS1030
            if (IsAuthorizationDeclaration(semanticModel, invocation, baseEndpoint, context.CancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the invocation really is BaseEndpoint's Policies or AllowAnonymous, rather than a
    /// same-named member of something else. Two false negatives this closes, either of which would
    /// silence the rule on an endpoint that authorizes nothing: a local function declared inside
    /// Configure() itself (a local void Policies(string s) { } defined and then called) -- rejected
    /// explicitly by the MethodKind.LocalFunction check below, because a local function's
    /// ContainingType resolves to whatever type lexically encloses it (the endpoint class, which of
    /// course derives from BaseEndpoint), not to a real member of BaseEndpoint's hierarchy; and an
    /// unrelated static helper (SomeHelper.Policies("x")), whose ContainingType is that helper, not
    /// BaseEndpoint, and is rejected by the walk itself.
    ///
    /// Modeled directly on EndpointContractAnalyzer.IsRouteDeclaration, including its fail-open
    /// stance when BaseEndpoint cannot be resolved at all: the check has nothing to check against,
    /// so the name-only match stands rather than the rule going silent everywhere for a reason
    /// nobody can see.
    /// </summary>
    private static bool IsAuthorizationDeclaration(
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

        // A local function's ContainingType resolves to the type that lexically encloses it -- here,
        // the endpoint class itself, which of course derives from BaseEndpoint -- so the walk below
        // would otherwise treat a local function named Policies as BaseEndpoint's Policies. A local
        // function is never a member BaseEndpoint declares, regardless of what type encloses it, so
        // this is rejected before the walk rather than by it.
        if (symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction })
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

    private static string? NameOf(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null,
    };
}
