using System.Text.Json;
using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Shokunin.Workflows.Json;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class DefinitionDeserializationTests
{
    private const string Json = """
    {
      "entityType": "sample",
      "version": 1,
      "dataSchema": { "type": "object", "properties": { "risk": { "type": "string" } } },
      "initial": "a",
      "states": {
        "a": { "activity": "a-wf", "on": { "go": [ { "when": "data.risk == 'high'", "to": "b" }, { "to": "c" } ] } },
        "b": { "terminal": true },
        "c": { }
      }
    }
    """;

    [Fact]
    public void Deserializes_states_transitions_guards_and_dataSchema()
    {
        var def = JsonSerializer.Deserialize<StatechartDefinition>(Json, ShokuninJsonOptions.DefinitionLoader)!;

        def.EntityType.Should().Be("sample");
        def.Initial.Should().Be("a");
        def.DataSchema!["type"]!.GetValue<string>().Should().Be("object");
        def.States.Should().ContainKeys("a", "b", "c");
        def.States["a"].Activity.Should().Be("a-wf");
        def.States["a"].On["go"].Should().HaveCount(2);
        def.States["a"].On["go"][0].When.Should().Be("data.risk == 'high'");
        def.States["a"].On["go"][0].To.Should().Be("b");
        def.States["a"].On["go"][1].When.Should().BeNull();   // default
        def.States["b"].Terminal.Should().BeTrue();
        def.States["c"].Terminal.Should().BeFalse();
    }
}
