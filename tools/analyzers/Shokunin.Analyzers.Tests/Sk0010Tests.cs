using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0010Tests
{
    [Fact]
    public async Task Concrete_SchemaStep_without_IStepMetadata_is_reported()
    {
        const string source = """
            using Shokunin.Workflows.Steps;

            public sealed class {|#0:UndocumentedStep|} : SchemaStep<object, object>
            {
            }
            """;

        await AnalyzerTestHarness.VerifyStepMetadata(
            source,
            new DiagnosticResult("SK0010", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("UndocumentedStep"));
    }

    [Fact]
    public async Task Concrete_SchemaStep_implementing_IStepMetadata_is_not_reported()
    {
        const string source = """
            using Shokunin.Workflows.Metadata;
            using Shokunin.Workflows.Steps;

            public sealed class DocumentedStep : SchemaStep<object, object>, IStepMetadata
            {
                public static StepMetadata Metadata { get; } = new("Documented", "Does work.", "General");
            }
            """;

        await AnalyzerTestHarness.VerifyStepMetadata(source);
    }

    [Fact]
    public async Task Abstract_intermediate_SchemaStep_base_is_exempt_but_concrete_descendant_is_checked()
    {
        const string source = """
            using Shokunin.Workflows.Steps;

            public abstract class DomainBaseStep<TIn, TOut> : SchemaStep<TIn, TOut>
            {
            }

            public sealed class {|#0:ConcreteDomainStep|} : DomainBaseStep<object, object>
            {
            }
            """;

        await AnalyzerTestHarness.VerifyStepMetadata(
            source,
            new DiagnosticResult("SK0010", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("ConcreteDomainStep"));
    }
}
