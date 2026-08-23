using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0004Tests
{
    private const string ThreeLayerRuleset = """
        *.Domain      -> *.Infrastructure
        *.Domain      -> *.Transport
        *.Transport   -> *.Infrastructure
        """;

    [Fact]
    public async Task Outward_reference_from_Domain_to_Infrastructure_is_reported()
    {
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
            ThreeLayerRuleset,
            source,
            new DiagnosticResult("SK0004", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments("*.Domain", "*.Infrastructure", "KataLauncher"));
    }

    [Fact]
    public async Task Inward_reference_from_Infrastructure_to_Domain_is_not_reported()
    {
        const string source = """
            namespace Shokunin.Modules.Sample.Domain
            {
                public class EntityInstance { }
            }

            namespace Shokunin.Modules.Sample.Infrastructure
            {
                public class KataLauncher
                {
                    private readonly Shokunin.Modules.Sample.Domain.EntityInstance _instance;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyLayers(ThreeLayerRuleset, source);
    }

    [Fact]
    public async Task Same_layer_reference_is_not_reported()
    {
        const string source = """
            namespace Shokunin.Modules.Sample.Domain
            {
                public class EntityInstance { }

                public class Handler
                {
                    private readonly EntityInstance _instance;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyLayers(ThreeLayerRuleset, source);
    }

    [Fact]
    public async Task Reference_to_a_type_outside_this_assembly_is_not_reported()
    {
        // A type from another module's compiled assembly (here, a source-declared stand-in
        // playing the role of a referenced assembly's type) is metadata to this compilation,
        // not a type ContainingAssembly equals the compilation's own — the same gate that
        // will let a future cross-module rule tell "another module's internals" apart from
        // "this module's own layers" without also re-flagging this module's own Domain code.
        const string source = """
            namespace Shokunin.Modules.Sample.Domain
            {
                public class Handler
                {
                    private readonly System.Text.StringBuilder _builder = new();
                }
            }
            """;

        await AnalyzerTestHarness.VerifyLayers(ThreeLayerRuleset, source);
    }
}
