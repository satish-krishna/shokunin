using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// SK0010: every concrete <c>Shokunin.Workflows.Steps.SchemaStep&lt;TInput, TOutput&gt;</c>
/// subclass must implement <c>Shokunin.Workflows.Metadata.IStepMetadata</c> so discovery endpoints
/// and in-process builders can read step metadata without constructing the step body.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StepMetadataAnalyzer : DiagnosticAnalyzer
{
    private const string SchemaStepMetadataName = "Shokunin.Workflows.Steps.SchemaStep`2";
    private const string StepMetadataInterfaceName = "Shokunin.Workflows.Metadata.IStepMetadata";

    internal static readonly DiagnosticDescriptor MissingStepMetadata = new(
        id: "SK0010",
        title: "Concrete SchemaStep subclass must implement IStepMetadata",
        messageFormat: "Workflow step '{0}' derives from SchemaStep<TInput, TOutput> and must implement IStepMetadata",
        category: "Workflows",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Every concrete Shokunin workflow step must provide static StepMetadata via IStepMetadata so discovery APIs and workflow builders can inspect steps without instantiating DI-constructed step bodies.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MissingStepMetadata);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var schemaStep = context.Compilation.GetTypeByMetadataName(SchemaStepMetadataName);
        if (schemaStep is null)
        {
            return;
        }

        var metadataInterface = context.Compilation.GetTypeByMetadataName(StepMetadataInterfaceName);

        context.RegisterSymbolAction(
            symbolContext => InspectType(symbolContext, schemaStep, metadataInterface),
            SymbolKind.NamedType);
    }

    private static void InspectType(
        SymbolAnalysisContext context,
        INamedTypeSymbol schemaStep,
        INamedTypeSymbol? metadataInterface)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract)
        {
            return;
        }

        if (!DerivesFrom(type, schemaStep))
        {
            return;
        }

        var implementsMetadata = metadataInterface is not null
            && type.AllInterfaces.Contains(metadataInterface, SymbolEqualityComparer.Default);

        if (!implementsMetadata)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                MissingStepMetadata,
                type.Locations[0],
                type.Name));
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
