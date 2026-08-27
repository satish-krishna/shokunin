using System;
using System.Collections.Immutable;
using System.Linq;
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

    /// <summary>The two calls that count as an authorization declaration. Matched by name, not by
    /// receiver: unlike SK0003's route verbs (Get/Post/...), these two names carry no realistic
    /// collision risk with an unrelated member on the same type.</summary>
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

        context.RegisterSymbolAction(
            symbolContext => InspectType(symbolContext, endpointInterface), SymbolKind.NamedType);
    }

    private static void InspectType(SymbolAnalysisContext context, INamedTypeSymbol endpointInterface)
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

        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(context.CancellationToken) is not ClassDeclarationSyntax declaration)
            {
                continue;
            }

            var configure = declaration.Members
                .OfType<MethodDeclarationSyntax>()
                .FirstOrDefault(m => m.Identifier.ValueText == "Configure");

            if (configure is null)
            {
                continue;
            }

            var declaresAuthorization = configure.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Select(i => i.Expression)
                .Select(NameOf)
                .Any(name => name is not null && AuthorizationDeclarations.Contains(name));

            if (!declaresAuthorization)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MissingAuthorization, declaration.Identifier.GetLocation(), type.Name));
            }
        }
    }

    private static string? NameOf(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null,
    };
}
