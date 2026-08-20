using FluentAssertions;
using Shokunin.Statecharts.Definition;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class StatechartLoaderSchemaTests
{
    private static string With(string dataSchema, string when) => $$"""
    {
      "entityType": "sample", "version": 1, "initial": "a",
      "dataSchema": {{dataSchema}},
      "states": { "a": { "on": { "go": [ { "when": "{{when}}", "to": "b" } ] } }, "b": { "terminal": true } }
    }
    """;

    [Fact]
    public void Rejects_a_dataSchema_that_is_not_valid_json_schema()
    {
        var act = () => new StatechartLoader().Load(With(""" { "type": 123 } """, "data.risk == 'x'"));
        act.Should().Throw<StatechartLoadException>().WithMessage("*dataSchema*");
    }

    [Fact]
    public void Rejects_a_guard_that_references_a_field_absent_from_dataSchema()
    {
        var schema = """ { "type": "object", "properties": { "risk": { "type": "string" } } } """;
        var act = () => new StatechartLoader().Load(With(schema, "data.riskLevl == 'high'"));  // typo
        act.Should().Throw<StatechartLoadException>().WithMessage("*riskLevl*");
    }

    [Fact]
    public void Accepts_a_guard_whose_fields_are_all_declared()
    {
        var schema = """ { "type": "object", "properties": { "risk": { "type": "string" } } } """;
        var def = new StatechartLoader().Load(With(schema, "data.risk == 'high'"));
        def.Should().NotBeNull();
    }

    [Fact]
    public void Scanner_extracts_simple_data_field_references()
    {
        GuardPathScanner.ReferencedDataFields("data.risk == 'high' && data.tier == 2")
            .Should().BeEquivalentTo("risk", "tier");
    }
}
