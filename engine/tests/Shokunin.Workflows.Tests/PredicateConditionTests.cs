using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Shokunin.Workflows.Binding;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class PredicateConditionTests
{
    [Theory]
    [InlineData("total > `100`", true)]
    [InlineData("total > `999`", false)]
    public void Jmespath_boolean_expression_resolves_to_a_bool_token(string expr, bool expected)
    {
        var data = new JsonObject { ["total"] = 500 };
        var selection = new JmesPathBinder().Select(data, expr);
        selection.Found.Should().BeTrue();
        selection.Value.Should().BeAssignableTo<JsonValue>()
            .Which.GetValueKind().Should().Be(expected ? JsonValueKind.True : JsonValueKind.False);
        Shokunin.Workflows.Loading.PredicateCondition.ToBool(selection, "wf", "step", expr).Should().Be(expected);
    }

    [Fact]
    public void Non_boolean_resolution_throws_naming_step_and_expr()
    {
        var selection = new JsonPathBinder().Select(new JsonObject { ["x"] = 1 }, "$.x");
        var act = () => Shokunin.Workflows.Loading.PredicateCondition.ToBool(selection, "wf", "cond1", "x");
        act.Should().Throw<System.InvalidOperationException>().WithMessage("*cond1*x*boolean*");
    }
}
