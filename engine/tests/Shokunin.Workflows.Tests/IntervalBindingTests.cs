using System;
using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.Loading;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class IntervalBindingTests
{
    [Fact]
    public void ToTimeSpan_parses_a_valid_duration_token()
    {
        var token = PathSelection.Match(JsonValue.Create("00:00:30"));
        IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x").Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ToTimeSpan_throws_on_null_token()
    {
        var act = () => IntervalBinding.ToTimeSpan(PathSelection.Missing, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*resolved*");
    }

    [Fact]
    public void ToTimeSpan_throws_on_non_duration_token()
    {
        var token = PathSelection.Match(JsonValue.Create("not-a-duration"));
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ToTimeSpan_throws_on_negative_duration()
    {
        var token = PathSelection.Match(JsonValue.Create("-00:05:00"));
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*negative*");
    }

    [Fact]
    public void ToTimeSpan_parses_an_ISO8601_duration_token()
    {
        var token = PathSelection.Match(JsonValue.Create("PT30M"));
        IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x").Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void ToTimeSpan_parses_a_multi_component_ISO8601_duration_token()
    {
        var token = PathSelection.Match(JsonValue.Create("P1DT2H"));
        IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x").Should().Be(TimeSpan.FromDays(1) + TimeSpan.FromHours(2));
    }

    [Fact]
    public void ToTimeSpan_throws_on_negative_ISO8601_duration()
    {
        var token = PathSelection.Match(JsonValue.Create("-PT5M"));
        var act = () => IntervalBinding.ToTimeSpan(token, "wf", "s", "$.x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*negative*");
    }

    [Fact]
    public void Iso8601_literal_PT2H_parses_to_two_hours()
    {
        const string json = """
        {
          "id": "wf-interval-iso-literal", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "PT2H" }
          ]
        }
        """;
        var loader = TimerTestHarness.BuildLoader();

        var definition = loader.Load(json);

        var step = definition.Steps.Single(s => s.Name == "d");
        var input = step.Inputs.OfType<MemberMapParameter>().Single();
        var body = new Delay();
        input.AssignInput(new object(), body, null!);
        body.Period.Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    public void Iso8601_negative_literal_is_rejected_at_load()
    {
        const string json = """
        {
          "id": "wf-interval-iso-negative-literal", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "-PT5M" }
          ]
        }
        """;
        var loader = TimerTestHarness.BuildLoader();

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>().WithMessage("*negative*");
    }
}
