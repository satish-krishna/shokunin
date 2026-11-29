using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class TransitionResolverTests
{
    private static TransitionResolver Resolver() => new(new BinderRegistry().Resolve("jmespath"));

    private static StateDefinition State() => new()
    {
        On = new Dictionary<string, IReadOnlyList<TransitionDefinition>>
        {
            ["build.succeeded"] = new[]
            {
                new TransitionDefinition { When = "data.riskLevel == 'high'", To = "test" },
                new TransitionDefinition { To = "deploy" }   // default
            }
        }
    };

    [Fact]
    public void First_matching_guard_wins()
    {
        var data = new JsonObject { ["riskLevel"] = "high" };
        Resolver().Resolve(State(), "build.succeeded", data)!.To.Should().Be("test");
    }

    [Fact]
    public void Falls_through_to_the_unconditional_default()
    {
        var data = new JsonObject { ["riskLevel"] = "low" };
        Resolver().Resolve(State(), "build.succeeded", data)!.To.Should().Be("deploy");
    }

    [Fact]
    public void Unhandled_event_resolves_to_null()
    {
        Resolver().Resolve(State(), "unknown.event", new JsonObject()).Should().BeNull();
    }
}
