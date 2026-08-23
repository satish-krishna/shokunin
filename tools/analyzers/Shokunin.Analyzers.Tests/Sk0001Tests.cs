using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0001Tests
{
    [Fact]
    public async Task Endpoint_deriving_from_ResultEndpoint_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Endpoint_deriving_straight_from_FastEndpoints_is_reported()
    {
        const string source = """
            using FastEndpoints;

            internal sealed class {|#0:BadEndpoint|} : Endpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0001", Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("BadEndpoint"));
    }

    [Fact]
    public async Task Abstract_endpoint_base_class_is_not_reported()
    {
        const string source = """
            using FastEndpoints;

            internal abstract class SharedBase<TRequest, TResponse> : Endpoint<TRequest, TResponse> { }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Endpoint_outside_a_module_assembly_is_not_reported()
    {
        const string source = """
            using FastEndpoints;

            internal sealed class HostEndpoint : Endpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.VerifyOutsideModules(source);
    }
}
