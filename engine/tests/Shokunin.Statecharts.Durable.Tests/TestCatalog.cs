using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// A <see cref="StatechartCatalog"/> over one fixed definition text, for the many tests in this
/// project that drive a single statechart. The resolver ignores the requested (id, version)
/// entirely, so a test may seed its entities with any pin it likes; a test that genuinely needs more
/// than one definition builds its own resolver instead (see <c>MultiDefinitionDispatchTests</c>).
/// </summary>
internal static class TestCatalog
{
    public const string DefinitionId = "test-def";
    public const int Version = 1;

    public static StatechartCatalog Over(string json) =>
        new(new FixedTextResolver(json), new StatechartLoader(), new BinderRegistry().Resolve("jmespath"));

    /// <summary>
    /// Returns <paramref name="json"/> with one state's <c>deadline.after</c> rewritten. The
    /// definition text is the only lever a test has now that the catalog compiles from text: mutating
    /// a loaded <see cref="StatechartDefinition"/> instance no longer reaches the runtime, because the
    /// catalog loads its own instance from this text.
    /// </summary>
    public static string WithDeadlineAfter(string json, string state, string after)
    {
        var doc = JsonNode.Parse(json);
        doc["states"]![state]!["deadline"]!["after"] = after;
        return doc.ToString();
    }

    private sealed class FixedTextResolver(string json) : IDefinitionTextResolver
    {
        public Task<string?> Resolve(string definitionId, int version, CancellationToken ct) =>
            Task.FromResult<string?>(json);
    }
}
