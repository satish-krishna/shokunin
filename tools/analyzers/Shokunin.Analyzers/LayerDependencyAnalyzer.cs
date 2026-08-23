using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// Enforces the layer map in ArchLayers.txt against the semantic model.
///
/// Layer dependency is a property of the reference graph, not of a file: a project reference
/// carries a type into scope regardless of which folder its consumer sits in, so a text search
/// over "Domain/*.cs" would miss the very violation this exists to catch. Roslyn has already
/// resolved that graph; this reads it instead of rebuilding it.
///
/// All three diagnostics are NotConfigurable, matching SK0001-SK0003: the severity lives in
/// compiled code, so .editorconfig, NoWarn, and #pragma cannot switch them off. SK0004 reports
/// a layer violation; SK0005 and SK0006 guard the ruleset itself, the same idea as SK0002 —
/// a check that goes green because its configuration vanished is paperwork, and deleting
/// ArchLayers.txt is neither a Write nor an Edit, so no PostToolUse hook sees it. This analyzer
/// is the only thing that does.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LayerDependencyAnalyzer : DiagnosticAnalyzer
{
    public const string RulesetFileName = "ArchLayers.txt";

    internal static readonly DiagnosticDescriptor LayerViolation = new(
        id: "SK0004",
        title: "Layer dependency violation",
        messageFormat: "'{0}' must not depend on '{1}': the type '{2}' lives there",
        category: "Architecture",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The layer map in ArchLayers.txt forbids this dependency. Fix the dependency, not the map.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    internal static readonly DiagnosticDescriptor EmptyRuleset = new(
        id: "SK0005",
        title: "Architecture ruleset is empty",
        messageFormat: "The architecture ruleset '{0}' is empty or missing; SK0004 enforced nothing",
        category: "Architecture",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A check that reports success because its configuration vanished is paperwork. Restore ArchLayers.txt.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });

    internal static readonly DiagnosticDescriptor MalformedRule = new(
        id: "SK0006",
        title: "Architecture ruleset line is malformed",
        messageFormat: "ArchLayers.txt line {0} is not a rule: '{1}'. Expected '<from> -> <to>'.",
        category: "Architecture",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A line that fails to parse must fail the build, not vanish silently — a ruleset that stays green because a typo quietly deleted a rule is paperwork. Fix the line in ArchLayers.txt.",
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(LayerViolation, EmptyRuleset, MalformedRule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var rules = LayerRule.Parse(ReadRuleset(context.Options), out var malformedLines);
        if (rules.Length == 0)
        {
            context.RegisterCompilationEndAction(end => end.ReportDiagnostic(
                Diagnostic.Create(EmptyRuleset, Location.None, RulesetFileName)));
            return;
        }

        if (malformedLines.Length > 0)
        {
            // A malformed line fails the build on its own, even though the other lines parsed
            // fine — otherwise rules.Length > 0 above keeps SK0005 quiet and a typo silently
            // deletes exactly one rule. One diagnostic per malformed line, same as SK0004
            // reports once per violation rather than collapsing them.
            context.RegisterCompilationEndAction(end =>
            {
                foreach (var malformed in malformedLines)
                {
                    end.ReportDiagnostic(Diagnostic.Create(
                        MalformedRule, Location.None, malformed.LineNumber, malformed.Text));
                }
            });
        }

        var assemblyName = context.Compilation.AssemblyName ?? string.Empty;

        context.RegisterSyntaxNodeAction(
            node => Inspect(node, rules, assemblyName),
            SyntaxKind.IdentifierName,
            SyntaxKind.GenericName,
            SyntaxKind.QualifiedName);
    }

    private static string? ReadRuleset(AnalyzerOptions options) =>
        options.AdditionalFiles
            .FirstOrDefault(file => Path.GetFileName(file.Path) == RulesetFileName)
            ?.GetText()?.ToString();

    private static void Inspect(SyntaxNodeAnalysisContext context, ImmutableArray<LayerRule> rules, string compilationAssemblyName)
    {
        // A QualifiedNameSyntax chain (type position, e.g.
        // "Shokunin.Modules.Workflows.Infrastructure.Kata.KataStep") produces one node per
        // segment, but every segment resolves within the same namespace — so only the
        // outermost node, which names the type actually referenced, is inspected. That avoids
        // reporting the same nested-type reference once per segment instead of once.
        //
        // A MemberAccessExpressionSyntax chain (expression position, e.g.
        // "Shokunin.Modules.Workflows.Infrastructure.KataLauncher.Instance.ToString()") is
        // different: each link resolves to a DIFFERENT type in a DIFFERENT namespace. Skipping
        // inner links here would silently miss exactly the link that matters, so every link in
        // a member-access chain is inspected on its own, even though a single violation can
        // then report more than once when several links in the same chain each name a
        // forbidden type. Noise beats silence.
        if (context.Node.Parent is QualifiedNameSyntax) return;

        var from = context.ContainingSymbol?.ContainingNamespace?.ToDisplayString();
        if (from is null) return;

        var symbol = context.SemanticModel.GetSymbolInfo(context.Node).Symbol;
        var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
        if (type is null) return;

        // Only a first-party type declared in this compilation's own assembly can violate the
        // layer map. A metadata-only reference — any NuGet package, the BCL, or a sibling
        // Shokunin.Modules.* assembly this compilation merely references — belongs to some
        // other assembly and is excluded here, even if its namespace happens to end in a
        // layer-shaped segment (a workflow-core internal named "*.Infrastructure", say).
        // Gating on assembly identity rather than type.Locations.Any(IsInSource) matters for a
        // future cross-module rule: a type from another module's assembly is metadata to this
        // compilation and IsInSource would always be false for it, which is exactly the wrong
        // answer once module number two needs that reference inspected instead of skipped.
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, context.Compilation.Assembly)) return;

        var to = type.ContainingNamespace?.ToDisplayString();
        if (to is null) return;

        foreach (var rule in rules)
        {
            if (!rule.Covers(from, to)) continue;

            context.ReportDiagnostic(Diagnostic.Create(
                LayerViolation, context.Node.GetLocation(), rule.From, rule.To, type.Name));
            return;
        }
    }
}
