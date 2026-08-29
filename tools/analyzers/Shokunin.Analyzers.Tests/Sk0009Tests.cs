using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0009Tests
{
    [Fact]
    public async Task Endpoint_declaring_no_authorization_is_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class {|#0:NakedEndpoint|} : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                }
            }
            """;

        await AnalyzerTestHarness.VerifyAuthorization(
            source,
            new DiagnosticResult("SK0009", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("NakedEndpoint"));
    }

    [Fact]
    public async Task Endpoint_declaring_a_policy_is_not_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class GuardedEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                    Policies("entities:read");
                }
            }
            """;

        await AnalyzerTestHarness.VerifyAuthorization(source);
    }

    [Fact]
    public async Task Endpoint_declaring_anonymity_explicitly_is_not_reported()
    {
        const string source = """
            using Shokunin.Web;

            internal sealed class OpenEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                    AllowAnonymous();
                }
            }
            """;

        await AnalyzerTestHarness.VerifyAuthorization(source);
    }

    [Fact]
    public async Task An_endpoint_with_no_Configure_method_at_all_is_reported()
    {
        // FastEndpoints supports attribute routing ([HttpGet("/v1/x")]) with no Configure() override
        // at all, and a derived endpoint inheriting Configure from a base also has none in its own
        // declaration. The old scan looked for a method literally named Configure in the endpoint's
        // OWN declaration and silently returned (no report) when it found none -- the same fail-open
        // shape already closed for local functions, left open one level up (whole-branch review,
        // Finding 2).
        const string source = """
            using Shokunin.Web;

            internal sealed class {|#0:AttributeRoutedEndpoint|} : ResultEndpoint<object, object>
            {
            }
            """;

        await AnalyzerTestHarness.VerifyAuthorization(
            source,
            new DiagnosticResult("SK0009", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("AttributeRoutedEndpoint"));
    }

    [Fact]
    public async Task An_endpoint_whose_Configure_delegates_to_a_helper_that_authorizes_is_not_reported()
    {
        // Configure() itself declares no Policies/AllowAnonymous call directly, only a call to a
        // sibling method that does. The whole-type scan must still find it, the same way
        // EndpointContractAnalyzer's route scan follows delegation.
        const string source = """
            using Shokunin.Web;

            internal sealed class DelegatingEndpoint : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                    ConfigureAuth();
                }

                private void ConfigureAuth()
                {
                    Policies("entities:read");
                }
            }
            """;

        await AnalyzerTestHarness.VerifyAuthorization(source);
    }

    [Fact]
    public async Task A_local_function_named_Policies_does_not_satisfy_the_rule()
    {
        // A name-only scan would see "Policies(" in Configure()'s syntax and stop looking, even
        // though this local function is not BaseEndpoint's Policies and authorizes nothing. A local
        // function is not a member of the enclosing class, so its ContainingType does not resolve to
        // BaseEndpoint, and the receiver check must reject it -- this is the exact false negative
        // this rule exists to prevent, reproduced inside the tool meant to catch it.
        const string source = """
            using Shokunin.Web;

            internal sealed class {|#0:SneakyEndpoint|} : ResultEndpoint<object, object>
            {
                public override void Configure()
                {
                    Get("/v1/things");
                    void Policies(string scope) { }
                    Policies("entities:read");
                }
            }
            """;

        await AnalyzerTestHarness.VerifyAuthorization(
            source,
            new DiagnosticResult("SK0009", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("SneakyEndpoint"));
    }
}
