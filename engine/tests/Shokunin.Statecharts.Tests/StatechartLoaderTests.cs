using System;
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartLoaderTests
{
    private static string Wrap(string states, string initial = "a") => $$"""
    { "entityType": "sample", "version": 1, "initial": "{{initial}}", "states": {{states}} }
    """;

    [Fact]
    public void Rejects_null_or_empty_json()
    {
        var loader = new StatechartLoader();
        Action nullAct = () => loader.Load(null!);
        Action emptyAct = () => loader.Load("");
        nullAct.Should().Throw<ArgumentException>();
        emptyAct.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Loads_a_valid_definition()
    {
        var def = new StatechartLoader().Load(Wrap("""{ "a": { "on": { "go": [ { "to": "b" } ] } }, "b": { "terminal": true } }"""));
        def.States.Should().ContainKeys("a", "b");
    }

    [Fact]
    public void Rejects_initial_that_is_not_a_state()
    {
        var act = () => new StatechartLoader().Load(Wrap("""{ "a": { "terminal": true } }""", initial: "missing"));
        act.Should().Throw<StatechartLoadException>().WithMessage("*initial*missing*");
    }

    [Fact]
    public void Rejects_transition_target_that_is_not_a_state()
    {
        var act = () => new StatechartLoader().Load(Wrap("""{ "a": { "on": { "go": [ { "to": "nowhere" } ] } } }"""));
        act.Should().Throw<StatechartLoadException>().WithMessage("*nowhere*");
    }

    [Fact]
    public void Rejects_blank_entityType()
    {
        var act = () => new StatechartLoader().Load("""{ "entityType": "  ", "version": 1, "initial": "a", "states": { "a": { "terminal": true } } }""");
        act.Should().Throw<StatechartLoadException>().WithMessage("*entityType*");
    }
}
