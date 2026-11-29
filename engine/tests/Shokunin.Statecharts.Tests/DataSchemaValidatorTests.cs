using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class DataSchemaValidatorTests
{
    private static JsonObject Schema() => JsonNode.Parse(
        """ { "type": "object", "properties": { "riskLevel": { "enum": ["high","medium","low"] } }, "required": ["riskLevel"] } """)!.AsObject();

    [Fact]
    public void Accepts_data_matching_declared_fields()
    {
        var v = new DataSchemaValidator(Schema());
        var act = () => v.Validate(new JsonObject { ["riskLevel"] = "high" });
        act.Should().NotThrow();
    }

    [Fact]
    public void Allows_additional_undeclared_fields_open()
    {
        var v = new DataSchemaValidator(Schema());
        var act = () => v.Validate(new JsonObject { ["riskLevel"] = "high", ["extra"] = 42 });
        act.Should().NotThrow();
    }

    [Fact]
    public void Rejects_a_declared_field_with_the_wrong_value()
    {
        var v = new DataSchemaValidator(Schema());
        var act = () => v.Validate(new JsonObject { ["riskLevel"] = "critical" });   // not in enum
        act.Should().Throw<DataValidationException>();
    }

    [Fact]
    public void Null_schema_is_a_no_op()
    {
        var act = () => new DataSchemaValidator(null).Validate(new JsonObject { ["anything"] = true });
        act.Should().NotThrow();
    }
}
