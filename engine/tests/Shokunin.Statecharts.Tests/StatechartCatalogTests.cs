using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartCatalogTests
{
    private const string Valid = """
    {
      "entityType": "feature",
      "version": 1,
      "initial": "plan",
      "states": {
        "plan": { "on": { "go": [ { "to": "done" } ] } },
        "done": { "terminal": true }
      }
    }
    """;

    private const string InitialActivity = """
    {
      "entityType": "feature",
      "version": 1,
      "initial": "plan",
      "states": {
        "plan": { "activity": "plan-wf", "on": { "go": [ { "to": "done" } ] } },
        "done": { "terminal": true }
      }
    }
    """;

    private sealed class StubResolver(string? text) : IDefinitionTextResolver
    {
        public int Calls { get; private set; }

        public Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(text);
        }
    }

    private static StatechartCatalog NewCatalog(IDefinitionTextResolver resolver) =>
        new(resolver, new StatechartLoader(), new BinderRegistry().Resolve("jmespath"));

    [Fact]
    public async Task Get_compiles_the_definition_its_resolver_returns()
    {
        var catalog = NewCatalog(new StubResolver(Valid));

        var compiled = await catalog.Get("feature-statechart", 1, CancellationToken.None);

        compiled.Definition.EntityType.Should().Be("feature");
        compiled.Definition.Initial.Should().Be("plan");
        compiled.Resolver.Should().NotBeNull();
        compiled.Validator.Should().NotBeNull();
    }

    [Fact]
    public async Task Get_resolves_each_version_exactly_once()
    {
        var resolver = new StubResolver(Valid);
        var catalog = NewCatalog(resolver);

        await catalog.Get("feature-statechart", 1, CancellationToken.None);
        await catalog.Get("feature-statechart", 1, CancellationToken.None);

        resolver.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Get_throws_when_the_version_does_not_resolve()
    {
        var catalog = NewCatalog(new StubResolver(null));

        var act = async () => await catalog.Get("missing", 7, CancellationToken.None);

        (await act.Should().ThrowAsync<StatechartLoadException>())
            .Which.Message.Should().Contain("missing").And.Contain("7");
    }

    [Fact]
    public async Task Get_rejects_a_definition_whose_initial_state_declares_an_activity()
    {
        var catalog = NewCatalog(new StubResolver(InitialActivity));

        var act = async () => await catalog.Get("feature-statechart", 1, CancellationToken.None);

        (await act.Should().ThrowAsync<StatechartLoadException>())
            .Which.Message.Should().Contain("plan-wf");
    }
}
