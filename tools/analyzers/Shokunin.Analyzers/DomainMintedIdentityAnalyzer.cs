using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Shokunin.Analyzers;

/// <summary>
/// Enforces the identity ownership rule recorded in docs/adr/0030-domain-minted-identity.md:
/// identity is minted by the domain before any store sees the entity, and a store writes that
/// value down rather than inventing one of its own.
///
/// Two shapes are decidable from symbols alone, and both are errors. An EF model configuration
/// asking the database to generate a key (ValueGeneratedOnAdd, ValueGeneratedOnAddOrUpdate,
/// UseIdentityColumn, UseSerialColumn, UseHiLo) is the relational form. A persisted member typed
/// MongoDB.Bson.ObjectId is the document form: the driver assigns one server-side for any document
/// that arrives without an _id, so declaring the member is enough to hand identity to the store.
///
/// SK0007 is NotConfigurable, matching SK0001-SK0006: the severity lives in compiled code, so
/// .editorconfig, NoWarn, and #pragma cannot switch it off.
///
/// Jurisdiction is every project the analyzer is attached to, which since ADR-0030 includes
/// engine/src as well as service/src. That widening is the point: the persistence adapters this
/// rule is about live in the engine, and a rule that cannot reach them enforces nothing.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DomainMintedIdentityAnalyzer : DiagnosticAnalyzer
{
    private const string ObjectIdMetadataName = "MongoDB.Bson.ObjectId";
    private const string BsonIdAttributeMetadataName = "MongoDB.Bson.Serialization.Attributes.BsonIdAttribute";

    /// <summary>The EF Core namespace root every store-assigned-identity API below is declared under,
    /// whether as an instance method on a builder or as a provider extension method. The check is on
    /// the resolved symbol's namespace, not on the name alone, so a first-party method that happens to
    /// be called UseHiLo is not swept up by a name match.</summary>
    private const string EntityFrameworkNamespaceRoot = "Microsoft.EntityFrameworkCore";

    /// <summary>The EF Core calls that hand key generation to the database. Each one is a way of
    /// saying "the store decides this value", which is exactly what this rule forbids.
    /// ValueGeneratedNever is deliberately absent: it is the fix, not the violation.</summary>
    private static readonly ImmutableHashSet<string> StoreAssignedIdentityCalls = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ValueGeneratedOnAdd",
        "ValueGeneratedOnAddOrUpdate",
        "UseIdentityColumn",
        "UseSerialColumn",
        "UseHiLo");

    internal static readonly DiagnosticDescriptor StoreAssignedIdentity = new(
        id: "SK0007",
        title: "Identity must be minted by the domain, not assigned by the store",
        messageFormat: "{0}; identity must be minted by the domain before any store sees the entity",
        category: "Persistence",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A store-assigned key does not exist until the round-trip returns, so an ordering nobody chose becomes load-bearing, and the store's own type (an int identity column, a Mongo ObjectId) climbs out of the row into the domain model and into the events other modules consume. Swapping the store then swaps everyone's id type with it. To satisfy this rule: mint a PseudoKey in the domain at construction, persist that value as the key, and tell each provider never to invent one -- EF with ValueGeneratedNever() on the key property, Mongo with a [BsonId] member holding the minted Guid (BsonGuidRepresentation.Standard) rather than an ObjectId.",
        customTags: WellKnownDiagnosticTags.NotConfigurable);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(StoreAssignedIdentity);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        context.RegisterSyntaxNodeAction(InspectInvocation, SyntaxKind.InvocationExpression);

        // Resolved once per compilation rather than per member. A compilation that does not
        // reference the Mongo driver cannot declare a member of this type, so there is nothing for
        // the document half of the rule to say and the callback is never registered. This is not an
        // SK0002-shaped "could not find what I was checking" hole: the absence of the type is proof
        // the violation is unreachable here, not evidence the analyzer is misconfigured.
        var objectId = context.Compilation.GetTypeByMetadataName(ObjectIdMetadataName);
        if (objectId is null) return;

        var bsonId = context.Compilation.GetTypeByMetadataName(BsonIdAttributeMetadataName);

        context.RegisterSymbolAction(
            symbolContext => InspectMember(symbolContext, objectId, bsonId),
            SymbolKind.Property,
            SymbolKind.Field);
    }

    private static void InspectInvocation(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;

        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            IdentifierNameSyntax identifier => (SimpleNameSyntax)identifier,
            _ => null,
        };

        if (name is null || !StoreAssignedIdentityCalls.Contains(name.Identifier.ValueText)) return;

        // The name match alone is not the rule. Only a method EF Core actually declares counts, so a
        // first-party helper that happens to share one of these names is not a violation of anything.
        if (context.SemanticModel.GetSymbolInfo(context.Node).Symbol is not IMethodSymbol method) return;
        if (!IsEntityFrameworkApi(method)) return;

        context.ReportDiagnostic(Diagnostic.Create(
            StoreAssignedIdentity,
            name.GetLocation(),
            $"'{name.Identifier.ValueText}()' asks the database to generate the key"));
    }

    /// <summary>
    /// True when the method is declared under Microsoft.EntityFrameworkCore. Extension methods are
    /// checked through ReducedFrom as well, because a reduced symbol's ContainingType is the class the
    /// extension is declared on, which is already the right answer -- but taking the original
    /// definition keeps the check correct for a constructed generic too.
    /// </summary>
    private static bool IsEntityFrameworkApi(IMethodSymbol method)
    {
        var declaring = (method.ReducedFrom ?? method).OriginalDefinition;
        var ns = declaring.ContainingType?.ContainingNamespace?.ToDisplayString();
        if (ns is null) return false;

        return ns.Equals(EntityFrameworkNamespaceRoot, StringComparison.Ordinal)
            || ns.StartsWith(EntityFrameworkNamespaceRoot + ".", StringComparison.Ordinal);
    }

    private static void InspectMember(SymbolAnalysisContext context, INamedTypeSymbol objectId, INamedTypeSymbol? bsonId)
    {
        var (member, memberType) = context.Symbol switch
        {
            IPropertySymbol property => ((ISymbol)property, property.Type),
            IFieldSymbol field => (field, field.Type),
            _ => (null, null),
        };

        if (member is null || memberType is null) return;

        // A locally scoped ObjectId -- a variable, a parameter, a return value reading someone else's
        // document -- is not persisted identity and is not this rule's business. Only a declared
        // member is, which is why the callback is registered on Property and Field alone.
        if (!IsObjectId(memberType, objectId)) return;

        var carriesBsonId = bsonId is not null && HasAttribute(member, bsonId);
        var detail = carriesBsonId
            ? $"'{member.Name}' is the [BsonId] of this document and is typed '{ObjectIdMetadataName}', which the server assigns on insert"
            : $"'{member.Name}' is a persisted member typed '{ObjectIdMetadataName}', which the server assigns on insert";

        context.ReportDiagnostic(Diagnostic.Create(
            StoreAssignedIdentity, member.Locations[0], detail));
    }

    /// <summary>ObjectId or ObjectId?; the nullable form is the same store-assigned value with one
    /// more way to be absent, so unwrapping it here keeps the obvious workaround from working.</summary>
    private static bool IsObjectId(ITypeSymbol type, INamedTypeSymbol objectId)
    {
        if (type is INamedTypeSymbol { IsGenericType: true } named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            type = named.TypeArguments[0];
        }

        return SymbolEqualityComparer.Default.Equals(type, objectId);
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attribute)
    {
        foreach (var data in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute)) return true;
        }

        return false;
    }
}
