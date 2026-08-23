using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0003Tests
{
    [Fact]
    public async Task Versioned_literal_route_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/instances/{id}");
                    AllowAnonymous();
                }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Double_digit_version_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Post("/v12/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Unversioned_route_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Get({|#0:"/instances/{id}"|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }

    [Fact]
    public async Task Non_literal_route_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                private const string Route = "/v1/things";
                public override void Configure() { Get({|#0:Route|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }

    [Fact]
    public async Task Every_route_in_a_Routes_call_is_checked()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Routes("/v1/a", {|#0:"/b"|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Routes"));
    }

    [Fact]
    public async Task Non_route_calls_in_Configure_are_ignored()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                    AllowAnonymous();
                }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Unversioned_route_inherited_from_an_abstract_base_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal abstract class ModuleEndpointBase : ResultEndpoint<object, object>
            {
                public override void Configure() { Get({|#0:"/things"|}); }
            }

            internal sealed class BadEndpoint : ModuleEndpointBase { }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }

    [Fact]
    public async Task Versioned_route_inherited_from_an_abstract_base_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal abstract class ModuleEndpointBase : ResultEndpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }
            }

            internal sealed class GoodEndpoint : ModuleEndpointBase { }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task Unversioned_route_reached_through_a_delegated_sibling_method_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() => SetUpRoutes();

                private void SetUpRoutes() { Get({|#0:"/things"|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }

    [Fact]
    public async Task Versioned_route_reached_through_a_delegated_sibling_method_is_accepted()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() => SetUpRoutes();

                private void SetUpRoutes() { Get("/v1/things"); }
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }
}
