using System;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Loading;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class IntervalBindingTests
{
    [Fact]
    public void ToTimeSpan_parses_a_valid_duration_token()
    {
        var token = JToken.FromObject("00:00:30");
        IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x").Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ToTimeSpan_throws_on_null_token()
    {
        var act = () => IntervalBinding.ToTimeSpan(null, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*resolved*");
    }

    [Fact]
    public void ToTimeSpan_throws_on_non_duration_token()
    {
        var token = JToken.FromObject("not-a-duration");
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ToTimeSpan_throws_on_negative_duration()
    {
        var token = JToken.FromObject("-00:05:00");
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*negative*");
    }
}
