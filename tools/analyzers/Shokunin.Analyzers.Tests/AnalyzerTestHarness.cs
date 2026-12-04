using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Shokunin.Analyzers;

namespace Shokunin.Analyzers.Tests;

internal static class AnalyzerTestHarness
{
    /// <summary>Stub declarations every test source prepends. The analyzer resolves both types by
    /// metadata name, and a source-declared type resolves exactly as a referenced one does, so the
    /// tests need no real FastEndpoints or Shokunin.Web reference.</summary>
    public const string Stubs = """
        namespace FastEndpoints
        {
            public interface IEndpoint { }
            public abstract class BaseEndpoint : IEndpoint
            {
                public void Get(string route) { }
                public void Post(string route) { }
                public void Put(string route) { }
                public void Patch(string route) { }
                public void Delete(string route) { }
                public void Routes(params string[] routes) { }
                public void AllowAnonymous() { }
                public void Policies(params string[] policies) { }
                // Virtual, not abstract: real FastEndpoints supports attribute routing
                // ([HttpGet("/v1/x")]) with no Configure() override at all, and Sk0009Tests needs
                // that shape to be constructible in order to prove SK0009 still catches it.
                public virtual void Configure() { }
            }
            public abstract class Endpoint<TRequest, TResponse> : BaseEndpoint { }
        }

        namespace Shokunin.Web
        {
            public abstract class ResultEndpoint<TRequest, TResponse>
                : FastEndpoints.Endpoint<TRequest, TResponse> { }
        }
        """;

    /// <summary>Runs the analyzer over Stubs + source in an assembly named like a real module, and
    /// asserts the reported diagnostics match exactly.</summary>
    public static async Task Verify(string source, params DiagnosticResult[] expected)
        => await Verify(Stubs, source, expected);

    /// <summary>Same as the two-argument overload, but with the stub set supplied by the caller
    /// instead of the default Stubs, so later tasks can reuse the harness with a different stub
    /// set rather than duplicating it.</summary>
    public static async Task Verify(string stubs, string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<EndpointContractAnalyzer, DefaultVerifier>
        {
            // source before stubs, not stubs before source: every test source opens with a using
            // directive, and stubs are top-level namespace declarations. A using directive is only
            // legal before all namespace-member declarations in a compilation unit (CS1529), so the
            // using directives in source must land ahead of the namespace blocks in stubs.
            TestCode = source + "\n" + stubs,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Modules.Sample").Solution);
        await test.RunAsync();
    }

    /// <summary>Same as Verify, but in an assembly outside the module naming convention, to prove
    /// the analyzer stays silent where it has no jurisdiction.</summary>
    public static async Task VerifyOutsideModules(string source)
    {
        var test = new CSharpAnalyzerTest<EndpointContractAnalyzer, DefaultVerifier>
        {
            // See the comment in Verify(string, string, DiagnosticResult[]) above: source must
            // precede stubs so its leading using directives satisfy CS1529.
            TestCode = source + "\n" + Stubs,
        };
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Host").Solution);
        await test.RunAsync();
    }

    /// <summary>Runs EndpointAuthorizationAnalyzer over Stubs + source in an assembly named like a
    /// real module, and asserts the reported diagnostics match exactly. A separate method rather
    /// than an overload of Verify: CSharpAnalyzerTest is generic in the analyzer type, so a distinct
    /// analyzer needs a distinct instantiation.</summary>
    public static async Task VerifyAuthorization(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<EndpointAuthorizationAnalyzer, DefaultVerifier>
        {
            // See Verify above: source precedes stubs so its leading using directives satisfy CS1529.
            TestCode = source + "\n" + Stubs,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Modules.Sample").Solution);
        await test.RunAsync();
    }

    /// <summary>Runs LayerDependencyAnalyzer over <paramref name="source"/> alone (SK0004-SK0006
    /// have nothing to do with the endpoint stubs above, so none are prepended) with
    /// <paramref name="ruleset"/> supplied as ArchLayers.txt via TestState.AdditionalFiles — the
    /// same mechanism AnalyzerOptions.AdditionalFiles surfaces at compile time, so this exercises
    /// the same file-name lookup LayerDependencyAnalyzer.ReadRuleset does rather than a shortcut
    /// around it. <paramref name="ruleset"/> is nullable so a test can prove SK0005's "missing
    /// file" branch, not only its "present but empty" branch.</summary>
    public static async Task VerifyLayers(string? ruleset, string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<LayerDependencyAnalyzer, DefaultVerifier>
        {
            TestCode = source,
        };

        if (ruleset is not null)
        {
            test.TestState.AdditionalFiles.Add((LayerDependencyAnalyzer.RulesetFileName, ruleset));
        }

        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Modules.Sample").Solution);
        await test.RunAsync();
    }

    /// <summary>Stub declarations for the SK0007 tests: just enough of EF Core's model-building
    /// surface and of the Mongo driver's BSON types for the analyzer to resolve real symbols in the
    /// namespaces it gates on. A source-declared type resolves exactly as a referenced one does, so
    /// these tests need neither EF Core nor the Mongo driver on the reference list.</summary>
    public const string IdentityStubs = """
        namespace Microsoft.EntityFrameworkCore.Metadata.Builders
        {
            public class PropertyBuilder
            {
                public PropertyBuilder ValueGeneratedOnAdd() => this;
                public PropertyBuilder ValueGeneratedOnAddOrUpdate() => this;
                public PropertyBuilder ValueGeneratedNever() => this;
                public PropertyBuilder HasMaxLength(int length) => this;
            }
        }

        namespace Microsoft.EntityFrameworkCore
        {
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            public static class RelationalPropertyBuilderExtensions
            {
                public static PropertyBuilder UseIdentityColumn(this PropertyBuilder builder) => builder;
                public static PropertyBuilder UseSerialColumn(this PropertyBuilder builder) => builder;
                public static PropertyBuilder UseHiLo(this PropertyBuilder builder) => builder;
            }
        }

        namespace MongoDB.Bson
        {
            public struct ObjectId { }
        }

        namespace MongoDB.Bson.Serialization.Attributes
        {
            public sealed class BsonIdAttribute : System.Attribute { }
            public sealed class BsonElementAttribute : System.Attribute
            {
                public BsonElementAttribute(string name) { }
            }
        }
        """;

    /// <summary>Runs DomainMintedIdentityAnalyzer over IdentityStubs + source and asserts the
    /// reported diagnostics match exactly. The assembly is named like an engine persistence adapter,
    /// because that is where SK0007's real targets live since ADR-0030 extended analyzer coverage to
    /// engine/src.</summary>
    public static async Task VerifyIdentity(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<DomainMintedIdentityAnalyzer, DefaultVerifier>
        {
            // See Verify above: source precedes stubs so its leading using directives satisfy CS1529.
            TestCode = source + "\n" + IdentityStubs,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Persistence.Sample").Solution);
        await test.RunAsync();
    }

    /// <summary>Runs CrossModuleReferenceAnalyzer with the test source compiled as
    /// <paramref name="fromAssembly"/> and <paramref name="referencedSource"/> compiled as a SEPARATE
    /// project named <paramref name="referencedAssembly"/>. Two projects, not one file: SK0008 reads
    /// ITypeSymbol.ContainingAssembly, and every type declared in one compilation shares that
    /// compilation's assembly, so a single-source test can only ever prove the silent case.</summary>
    public static async Task VerifyCrossModule(
        string fromAssembly,
        string referencedAssembly,
        string referencedSource,
        string source,
        params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<CrossModuleReferenceAnalyzer, DefaultVerifier>
        {
            TestCode = source,
        };

        test.TestState.AdditionalProjects.Add(referencedAssembly, new ProjectState(
            referencedAssembly, LanguageNames.CSharp, "/Referenced/", "cs"));
        test.TestState.AdditionalProjects[referencedAssembly].Sources.Add(("Referenced.cs", referencedSource));
        test.TestState.AdditionalProjectReferences.Add(referencedAssembly);

        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName(fromAssembly).Solution);
        await test.RunAsync();
    }

    public const string StepMetadataStubs = """
        namespace Shokunin.Workflows.Steps
        {
            public abstract class SchemaStep<TInput, TOutput> { }
        }

        namespace Shokunin.Workflows.Metadata
        {
            public sealed class StepMetadata
            {
                public StepMetadata(string displayName, string description, string category) { }
            }

            public interface IStepMetadata
            {
            }
        }
        """;

    public static async Task VerifyStepMetadata(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<StepMetadataAnalyzer, DefaultVerifier>
        {
            TestCode = source + "\n" + StepMetadataStubs,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        test.SolutionTransforms.Add((solution, projectId) =>
            solution.GetProject(projectId)!.WithAssemblyName("Shokunin.Workflows.Sample").Solution);
        await test.RunAsync();
    }
}
