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
}
