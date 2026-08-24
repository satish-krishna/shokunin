using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// SK0008: a module may reference another module only through that module's .Contracts assembly.
///
/// Built the same way LayerDependencyAnalyzer is — off the semantic model, per syntax node, using the
/// compilation's assembly name and the resolved type's containing assembly. A cross-module reach is a
/// property of the reference graph, not of a file, so a text search over imports would miss it.
///
/// NotConfigurable, like every other rule in this set: the severity lives in compiled code, so
/// .editorconfig, NoWarn, and #pragma cannot switch it off. ADR-0028 named module number two as the
/// trigger for this rule, and this slice is it.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CrossModuleReferenceAnalyzer : DiagnosticAnalyzer
{
    internal static readonly DiagnosticDescriptor CrossModuleReach = new(
        id: "SK0008",
        title: "Cross-module reference bypasses the Contracts assembly",
        messageFormat: "'{0}' may reach module '{1}' only through '{2}': the type '{3}' lives in '{4}'",
        category: "Architecture",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A module's internals are its own. Move what the caller needs onto that module's .Contracts assembly, or stop reaching across.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(CrossModuleReach);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var assemblyName = context.Compilation.AssemblyName;
        if (ModuleIdentity.ModuleOf(assemblyName) is null)
        {
            // Out of jurisdiction: the host, the shared kernel, the web layer, and every engine library
            // are free to reference whatever they reference.
            return;
        }

        context.RegisterSyntaxNodeAction(
            node => Inspect(node, assemblyName!),
            SyntaxKind.IdentifierName,
            SyntaxKind.GenericName,
            SyntaxKind.QualifiedName);
    }

    private static void Inspect(SyntaxNodeAnalysisContext context, string assemblyName)
    {
        // Same reasoning as LayerDependencyAnalyzer: a QualifiedNameSyntax chain produces one node per
        // segment but every segment resolves within one namespace, so only the outermost is inspected.
        if (context.Node.Parent is QualifiedNameSyntax)
        {
            return;
        }

        var symbol = context.SemanticModel.GetSymbolInfo(context.Node).Symbol;
        var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
        var referenced = type?.ContainingAssembly?.Name;
        if (referenced is null || !ModuleIdentity.IsIllegalReach(assemblyName, referenced))
        {
            return;
        }

        var target = ModuleIdentity.ModuleOf(referenced)!;
        context.ReportDiagnostic(Diagnostic.Create(
            CrossModuleReach,
            context.Node.GetLocation(),
            assemblyName,
            target,
            ModuleIdentity.ContractsAssemblyFor(target),
            type!.Name,
            referenced));
    }
}
