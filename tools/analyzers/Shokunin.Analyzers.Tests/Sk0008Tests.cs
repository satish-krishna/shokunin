using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Shokunin.Analyzers.Tests;

public class Sk0008Tests
{
    private const string DefinitionsInternals = """
        namespace Shokunin.Modules.Definitions.Domain
        {
            public class DefinitionPublisher { }
        }
        """;

    private const string DefinitionsContracts = """
        namespace Shokunin.Modules.Definitions.Contracts
        {
            public interface IDefinitionCatalog { }
        }
        """;

    [Fact]
    public async Task Reaching_another_modules_internals_is_reported()
    {
        const string source = """
            namespace Shokunin.Modules.Workflows
            {
                public class Seeder
                {
                    private readonly {|#0:Shokunin.Modules.Definitions.Domain.DefinitionPublisher|} _publisher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions",
            DefinitionsInternals,
            source,
            new DiagnosticResult("SK0008", DiagnosticSeverity.Error)
                .WithLocation(0)
                .WithArguments(
                    "Shokunin.Modules.Workflows",
                    "Definitions",
                    "Shokunin.Modules.Definitions.Contracts",
                    "DefinitionPublisher",
                    "Shokunin.Modules.Definitions"));
    }

    [Fact]
    public async Task Reaching_another_modules_contracts_is_not_reported()
    {
        const string source = """
            namespace Shokunin.Modules.Workflows
            {
                public class Seeder
                {
                    private readonly Shokunin.Modules.Definitions.Contracts.IDefinitionCatalog _catalog;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Modules.Workflows",
            "Shokunin.Modules.Definitions.Contracts",
            DefinitionsContracts,
            source);
    }

    [Fact]
    public async Task A_provider_adapter_reaching_its_own_modules_port_is_not_reported()
    {
        // The false positive that sinks a naive prefix rule. This assembly IS part of the Definitions
        // module; referencing the module's own port is internal, not a cross-module reach.
        const string source = """
            namespace Shokunin.Modules.Definitions.Persistence.Postgres
            {
                public class PgDefinitionStore
                {
                    private readonly Shokunin.Modules.Definitions.Domain.DefinitionPublisher _publisher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Modules.Definitions.Persistence.Postgres",
            "Shokunin.Modules.Definitions",
            DefinitionsInternals,
            source);
    }

    [Fact]
    public async Task A_non_module_assembly_reaching_module_internals_is_not_reported()
    {
        // The composition root wires modules by construction; it is out of this rule's jurisdiction.
        const string source = """
            namespace Shokunin.Host
            {
                public class Program
                {
                    private readonly Shokunin.Modules.Definitions.Domain.DefinitionPublisher _publisher;
                }
            }
            """;

        await AnalyzerTestHarness.VerifyCrossModule(
            "Shokunin.Host",
            "Shokunin.Modules.Definitions",
            DefinitionsInternals,
            source);
    }
}
