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

    [Fact]
    public async Task A_dependency_method_named_Get_is_not_reported()
    {
        // The false positive that provoked this: a domain port whose member happens to share a name
        // with a FastEndpoints route verb. Matching by name alone made every non-literal argument of
        // store.Get(...) look like an unversioned route.
        const string source = """
            using Shokunin.Web;

            internal interface IThingStore
            {
                object Get(string id, int version);
            }

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                private readonly IThingStore _store = null!;

                public override void Configure() { Get("/v1/things/{id}"); }

                public object Handle(string id, int version) => _store.Get(id, version);
            }
            """;

        await AnalyzerTestHarness.Verify(source);
    }

    [Fact]
    public async Task A_route_call_whose_symbol_does_not_resolve_is_not_reported()
    {
        // An invocation that resolves to nothing is not known to be a route at all, so treating it
        // as one would resurrect the very false positive above for every call site whose reference
        // failed to load. The compiler already errors on this code; a second diagnostic that only
        // ever fires alongside CS0103 adds nothing. "Unverifiable is failed" governs the CONTENT of
        // a route argument, once the call is known to be a route.
        const string source = """
            using Shokunin.Web;

            internal sealed class GoodEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Get("/v1/things"); }

                public void Handle(string id) { {|#0:Missing|}.Get(id); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            source,
            DiagnosticResult.CompilerError("CS0103").WithLocation(0).WithArguments("Missing"));
    }

    [Fact]
    public async Task An_unversioned_route_is_still_reported_when_BaseEndpoint_cannot_be_resolved()
    {
        // Fail closed: if FastEndpoints' route-declaring base cannot be resolved, the receiver check
        // has nothing to check against, and a rule that goes quiet because it lost its bearings is
        // paperwork. The name-only match is what it falls back to.
        const string stubs = """
            namespace FastEndpoints
            {
                public interface IEndpoint { }
                public abstract class Endpoint<TRequest, TResponse> : IEndpoint
                {
                    public void Get(string route) { }
                    public abstract void Configure();
                }
            }

            namespace Shokunin.Web
            {
                public abstract class ResultEndpoint<TRequest, TResponse>
                    : FastEndpoints.Endpoint<TRequest, TResponse> { }
            }
            """;

        const string source = """
            using Shokunin.Web;

            internal sealed class BadEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure() { Get({|#0:"/things"|}); }
            }
            """;

        await AnalyzerTestHarness.Verify(
            stubs,
            source,
            new DiagnosticResult("SK0003", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("Get"));
    }
}
