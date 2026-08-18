using FluentAssertions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class PredicateConditionTests
{
    [Theory]
    [InlineData("total > `100`", true)]
    [InlineData("total > `999`", false)]
    public void Jmespath_boolean_expression_resolves_to_a_bool_token(string expr, bool expected)
    {
        var data = new JObject { ["total"] = 500 };
        var token = new JmesPathBinder().Select(data, expr);
        token.Should().BeOfType<JValue>().Which.Type.Should().Be(JTokenType.Boolean);
        Switchyard.Workflows.Loading.PredicateCondition.ToBool(token, "wf", "step", expr).Should().Be(expected);
    }

    [Fact]
    public void Non_boolean_resolution_throws_naming_step_and_expr()
    {
        var token = new JObject { ["x"] = 1 }.SelectToken("x"); // a number, not a bool
        var act = () => Switchyard.Workflows.Loading.PredicateCondition.ToBool(token, "wf", "cond1", "x");
        act.Should().Throw<System.InvalidOperationException>().WithMessage("*cond1*x*boolean*");
    }
}
