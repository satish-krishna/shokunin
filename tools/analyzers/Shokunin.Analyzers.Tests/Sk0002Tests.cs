using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0002Tests
{
    // Deliberately omits Shokunin.Web.ResultEndpoint: that absence is the whole point of SK0002.
    private const string FastEndpointsOnly = """
        namespace FastEndpoints
        {
            public interface IEndpoint { }
            public abstract class BaseEndpoint : IEndpoint
            {
                public void Get(string route) { }
                public abstract void Configure();
            }
            public abstract class Endpoint<TRequest, TResponse> : BaseEndpoint { }
        }
        """;

    [Fact]
    public async Task Endpoints_present_but_ResultEndpoint_missing_fails_the_build()
    {
        const string source = """
            using FastEndpoints;

            internal sealed class SomeEndpoint : Endpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            FastEndpointsOnly,
            source,
            new DiagnosticResult("SK0002", DiagnosticSeverity.Error)
                .WithArguments("Shokunin.Web.ResultEndpoint`2"));
    }

    [Fact]
    public async Task No_endpoints_declared_means_no_SK0002()
    {
        const string source = """
            internal sealed class NotAnEndpoint { }
            """;

        await AnalyzerTestHarness.Verify(FastEndpointsOnly, source);
    }
}
