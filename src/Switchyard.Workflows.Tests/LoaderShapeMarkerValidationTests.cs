using System;
using FluentAssertions;
using Switchyard.Workflows.Loading;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Load-time fail-fast validation that a step declares AT MOST ONE shape marker among
/// <c>foreach</c>/<c>if</c>/<c>while</c>/<c>branches</c>/<c>delay</c>/<c>schedule</c>/<c>recur</c>
/// (the <see cref="StepDefinition"/> shape-marker properties). Before this fix, a step declaring two
/// or more markers at once was NOT rejected -- <c>SwitchyardDefinitionLoader</c>'s
/// <c>_strategies.First(Handles)</c> silently took the first matching strategy (definition order:
/// foreach/if/while/parallel/delay/recur/schedule) and dropped the rest, a silent first-wins
/// precedence that violates this codebase's anti-silent-failure stance. Uses
/// <see cref="TimerTestHarness.BuildLoader"/> (the shared hand-constructed, no-DI-container loader
/// helper) since these are load/validation-only tests that never start a workflow -- the shared
/// "noop" stepType (<see cref="NoopStep"/>) needs no DI registration.
/// </summary>
public class LoaderShapeMarkerValidationTests
{
    [Fact]
    public void Rejects_a_step_declaring_both_delay_and_recur()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "steps": [
            {
              "id": "bad", "stepType": "noop", "delay": "00:00:01",
              "recur": { "every": "00:00:01", "until": "$.done" }
            }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'bad'*delay*recur*");
    }

    [Fact]
    public void Rejects_a_step_declaring_both_if_and_foreach()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "steps": [
            { "id": "bad", "stepType": "noop", "if": "run", "foreach": "$.items" }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'bad'*if*foreach*");
    }

    [Fact]
    public void Allows_a_plain_leaf_step_with_no_shape_marker_at_all()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "steps": [ { "id": "a", "stepType": "noop" } ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().NotThrow();
    }

    [Fact]
    public void Allows_a_container_step_declaring_exactly_one_shape_marker()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "steps": [
            { "id": "r", "stepType": "noop", "recur": { "every": "00:00:01", "until": "$.done" },
              "do": [ { "id": "b", "stepType": "noop" } ] }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().NotThrow();
    }
}
