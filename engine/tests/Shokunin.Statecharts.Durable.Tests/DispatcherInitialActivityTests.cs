using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Regression for the silent-stall defect (code-review finding on PR #15): the durable
/// <see cref="StatechartDispatcher"/> cannot launch an initial state's activity (its <c>Create</c>
/// writes the entity <c>InProgress</c> and returns without launching anything), so such an entity
/// sits <c>InProgress</c> forever with no running work. Plan 1's in-memory
/// <c>StatechartRuntime.Create</c> DOES launch it, so this is a durable-path limitation, not a
/// definition error -- rejecting it in the shared loader would break a real in-memory capability.
/// The dispatcher therefore fails fast at construction (host boot), turning the silent runtime stall
/// into a loud, early failure until the durable path grows a real initial-activity launch.
/// </summary>
public class DispatcherInitialActivityTests
{
    // scopeFactory/syncRunner/entityLock/logger are irrelevant to this behavior: the validation is
    // the first thing the constructor does, before any of them is touched, so null is the clearest
    // stand-in here.
    private static StatechartDispatcher Construct(StatechartDefinition def) =>
        new(scopeFactory: null!, def, () => DateTimeOffset.UtcNow, syncRunner: null!, entityLock: null!, logger: null!);

    private static StatechartDefinition DefWithInitial(StateDefinition initial) => new()
    {
        EntityType = "widget",
        Initial = "start",
        States = new Dictionary<string, StateDefinition> { ["start"] = initial },
    };

    [Fact]
    public void Rejects_a_definition_whose_initial_state_declares_an_activity()
    {
        var def = DefWithInitial(new StateDefinition { Activity = "kickoff-wf" });

        var act = () => Construct(def);

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*start*");
    }

    [Fact]
    public void Accepts_a_definition_whose_initial_state_has_no_activity()
    {
        var def = DefWithInitial(new StateDefinition());

        var act = () => Construct(def);

        act.Should().NotThrow();
    }
}
