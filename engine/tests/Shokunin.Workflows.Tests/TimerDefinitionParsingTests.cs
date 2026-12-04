using System.Text.Json;
using FluentAssertions;
using Shokunin.Workflows.Json;
using Shokunin.Workflows.Loading;
using Xunit;

namespace Shokunin.Workflows.Tests;

public class TimerDefinitionParsingTests
{
    [Fact]
    public void Parses_delay_schedule_and_recur_fields()
    {
        const string json = """
        {
          "id": "wf", "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "d", "stepType": "noop", "delay": "00:05:00", "next": "s" },
            { "id": "s", "stepType": "noop", "schedule": "01:00:00", "do": [ { "id": "b1", "stepType": "noop" } ] },
            { "id": "r", "stepType": "noop", "recur": { "every": "00:01:00", "until": "$.done" }, "do": [ { "id": "b2", "stepType": "noop" } ] }
          ]
        }
        """;

        var def = JsonSerializer.Deserialize<ShokuninDefinition>(json, ShokuninJsonOptions.DefinitionLoader)!;

        def.Steps[0].Delay.Should().Be("00:05:00");
        def.Steps[1].Schedule.Should().Be("01:00:00");
        def.Steps[2].Recur.Should().NotBeNull();
        def.Steps[2].Recur!.Every.Should().Be("00:01:00");
        def.Steps[2].Recur!.Until.Should().Be("$.done");
    }
}
