using System;
using FluentAssertions;
using Shokunin.Workflows.Loading;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Load-time fail-fast validation that a step declares AT MOST ONE shape marker among
/// <c>foreach</c>/<c>if</c>/<c>while</c>/<c>branches</c>/<c>delay</c>/<c>schedule</c>/<c>recur</c>/
/// <c>waitFor</c> (the <see cref="StepDefinition"/> shape-marker properties). Before this fix, a step
/// declaring two or more markers at once was NOT rejected -- <c>ShokuninDefinitionLoader</c>'s
/// <c>_strategies.First(Handles)</c> silently took the first matching strategy (definition order:
/// foreach/if/while/parallel/delay/recur/schedule/waitFor) and dropped the rest, a silent first-wins
/// precedence that violates this codebase's anti-silent-failure stance. Uses
/// <see cref="TimerTestHarness.BuildLoader"/> (the shared hand-constructed, no-DI-container loader
/// helper) since these are load/validation-only tests that never start a workflow -- the shared
/// "noop" stepType (<see cref="NoopStep"/>) needs no DI registration.
/// </summary>
/// <remarks>
/// The check also recurses into every container's <c>do</c>/<c>branches</c> body steps (see
/// <see cref="Rejects_a_foreach_body_step_declaring_both_delay_and_recur"/>) -- NOT because
/// <c>StrategyFor</c> is ever dispatched on a body step (it isn't), but because the existing
/// per-strategy body checks are themselves inconsistent/incomplete (e.g.
/// <c>ForeachStrategy</c>'s own body check looks only at <c>Foreach</c>, so a body step declaring
/// <c>delay</c> + <c>recur</c> together would sail past it with no diagnostic at all absent this
/// recursive check). See <see cref="ShapeMarkerValidation"/>'s own remarks for the full rationale.
/// </remarks>
public class LoaderShapeMarkerValidationTests
{
    [Fact]
    public void Rejects_a_step_declaring_both_delay_and_recur()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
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
    public void Rejects_a_step_declaring_both_waitFor_and_delay()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "bad", "stepType": "noop", "delay": "00:00:01",
              "waitFor": { "event": "kata.done", "key": "corr-1" }
            }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'bad'*delay*waitFor*");
    }

    [Fact]
    public void Rejects_a_step_declaring_both_publishEvent_and_delay()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "bad", "stepType": "noop", "delay": "00:00:01",
              "publishEvent": { "event": "kata.done", "key": "corr-1" }
            }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'bad'*delay*publishEvent*");
    }

    [Fact]
    public void Rejects_a_step_declaring_both_if_and_foreach()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "bad", "stepType": "noop", "if": "run", "foreach": "$.items" }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'bad'*if*foreach*");
    }

    // ------------------------------------------------------------------------------------------
    // Recursion into container bodies/branches: a nested step is exactly as vulnerable to a
    // multi-marker conflict as a top-level one, and (unlike a top-level step) the owning
    // strategy's own body-marker check does not reliably catch it -- ForeachStrategy's body check
    // (ValidateForeachShape) looks only at bodyDef.Foreach, so a body step declaring delay + recur
    // together is NOT rejected by ForeachStrategy itself; only ShapeMarkerValidation's recursion
    // catches it.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Rejects_a_foreach_body_step_declaring_both_delay_and_recur()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "loop", "stepType": "foreach", "foreach": "$.items",
              "do": [
                {
                  "id": "b", "stepType": "noop", "delay": "00:00:01",
                  "recur": { "every": "00:00:01", "until": "$.done" }
                }
              ]
            }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'b'*delay*recur*");
    }

    [Fact]
    public void Rejects_a_parallel_branch_step_declaring_both_delay_and_branches()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            {
              "id": "par", "stepType": "parallel",
              "branches": [
                [
                  {
                    "id": "b", "stepType": "noop", "delay": "00:00:01",
                    "branches": [ [ { "id": "c", "stepType": "noop" } ] ]
                  }
                ]
              ]
            }
          ]
        }
        """;
        var act = () => TimerTestHarness.BuildLoader().Load(json);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'b'*delay*branches*");
    }

    [Fact]
    public void Allows_a_plain_leaf_step_with_no_shape_marker_at_all()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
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
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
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
