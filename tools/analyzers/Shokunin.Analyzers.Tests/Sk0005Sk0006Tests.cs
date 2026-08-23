using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0005Sk0006Tests
{
    private const string SomeSource = """
        namespace Shokunin.Modules.Sample.Domain
        {
            public class EntityInstance { }
        }
        """;

    [Fact]
    public async Task Missing_ruleset_file_reports_SK0005()
    {
        await AnalyzerTestHarness.VerifyLayers(
            ruleset: null,
            source: SomeSource,
            new DiagnosticResult("SK0005", DiagnosticSeverity.Error)
                .WithArguments(LayerDependencyAnalyzer.RulesetFileName));
    }

    [Fact]
    public async Task Empty_ruleset_file_reports_SK0005()
    {
        await AnalyzerTestHarness.VerifyLayers(
            ruleset: "   \n  \n",
            source: SomeSource,
            new DiagnosticResult("SK0005", DiagnosticSeverity.Error)
                .WithArguments(LayerDependencyAnalyzer.RulesetFileName));
    }

    [Fact]
    public async Task Ruleset_with_only_comments_reports_SK0005()
    {
        const string commentsOnly = """
            # nothing here yet
            # still nothing
            """;

        await AnalyzerTestHarness.VerifyLayers(
            commentsOnly,
            SomeSource,
            new DiagnosticResult("SK0005", DiagnosticSeverity.Error)
                .WithArguments(LayerDependencyAnalyzer.RulesetFileName));
    }

    [Fact]
    public async Task Malformed_line_reports_SK0006_once_per_bad_line()
    {
        const string ruleset = """
            *.Domain -> *.Infrastructure
            this line has no arrow in it
            *.Domain ->
            """;

        await AnalyzerTestHarness.VerifyLayers(
            ruleset,
            SomeSource,
            new DiagnosticResult("SK0006", DiagnosticSeverity.Error)
                .WithArguments(2, "this line has no arrow in it"),
            new DiagnosticResult("SK0006", DiagnosticSeverity.Error)
                .WithArguments(3, "*.Domain ->"));
    }

    [Fact]
    public async Task Malformed_line_does_not_stop_the_valid_lines_from_enforcing()
    {
        const string ruleset = """
            *.Domain -> *.Infrastructure
            this line has no arrow in it
            """;

        const string source = """
            namespace Shokunin.Modules.Sample.Infrastructure
            {
                public class KataLauncher { }
            }

            namespace Shokunin.Modules.Sample.Domain
            {
                public class Handler
                {
                    private readonly {|#0:Shokunin.Modules.Sample.Infrastructure.KataLauncher|} _launcher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyLayers(
            ruleset,
            source,
            new DiagnosticResult("SK0006", DiagnosticSeverity.Error)
                .WithArguments(2, "this line has no arrow in it"),
            new DiagnosticResult("SK0004", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("*.Domain", "*.Infrastructure", "KataLauncher"));
    }
}
