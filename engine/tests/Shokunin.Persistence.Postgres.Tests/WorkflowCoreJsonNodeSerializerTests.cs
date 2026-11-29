using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using FluentAssertions;
using Newtonsoft.Json;
using Shokunin.Persistence.EntityFramework;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

public class WorkflowCoreJsonNodeSerializerTests
{
    private static JsonSerializerSettings CreateSettings()
    {
        var settings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.All,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
        };
        WorkflowCoreJsonNodeSerializer.Configure(settings);
        return settings;
    }

    [Fact]
    public void Round_trips_JsonObject_without_double_escaping()
    {
        var settings = CreateSettings();
        var original = new JsonObject
        {
            ["entityId"] = "f1",
            ["count"] = 42,
            ["nested"] = new JsonObject { ["ok"] = true },
            ["items"] = new JsonArray("a", "b"),
            ["empty"] = null,
        };

        var wire = JsonConvert.SerializeObject(original, settings);
        wire.Should().Contain("\"v\":{\"entityId\":\"f1\"");
        wire.Should().NotContain("\\\"entityId\\\"");

        var deserialized = JsonConvert.DeserializeObject(wire, settings);
        var result = deserialized.Should().BeOfType<JsonObject>().Subject;
        result["entityId"]!.GetValue<string>().Should().Be("f1");
        result["count"]!.GetValue<int>().Should().Be(42);
        result["nested"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        result["items"]!.AsArray().Count.Should().Be(2);
        result.ContainsKey("empty").Should().BeTrue();
        result["empty"].Should().BeNull();
    }

    [Fact]
    public void Round_trips_JsonArray_ControlPersistenceData_and_scalars()
    {
        var settings = CreateSettings();

        var arrayWire = JsonConvert.SerializeObject(new JsonArray(1, 2, 3), settings);
        JsonConvert.DeserializeObject(arrayWire, settings).Should().BeOfType<JsonArray>()
            .Which.Count.Should().Be(3);

        var controlWire = JsonConvert.SerializeObject(new ControlPersistenceData { ChildrenActive = true }, settings);
        JsonConvert.DeserializeObject(controlWire, settings).Should().BeOfType<ControlPersistenceData>()
            .Which.ChildrenActive.Should().BeTrue();

        var strWire = JsonConvert.SerializeObject("hello", settings);
        JsonConvert.DeserializeObject(strWire, settings).Should().Be("hello");

        var nullWire = JsonConvert.SerializeObject(null, settings);
        JsonConvert.DeserializeObject(nullWire, settings).Should().BeNull();
    }

    [Fact]
    public void Rejects_disallowed_gadget_types_via_SerializationBinder()
    {
        var settings = CreateSettings();
        var malicious = """{"$type":"System.Diagnostics.Process, System.Diagnostics.Process"}""";

        var act = () => JsonConvert.DeserializeObject(malicious, settings);
        act.Should().Throw<JsonSerializationException>()
            .WithInnerException<JsonSerializationException>()
            .WithMessage("*not permitted*");
    }

    [Fact]
    public void Rejects_disallowed_generic_type_arguments()
    {
        var settings = CreateSettings();
        var malicious = """{"$type":"System.Collections.Generic.List`1[[System.Diagnostics.Process, System.Diagnostics.Process]], System.Private.CoreLib","$values":[]}""";

        var act = () => JsonConvert.DeserializeObject(malicious, settings);
        act.Should().Throw<JsonSerializationException>()
            .WithInnerException<JsonSerializationException>()
            .WithMessage("*not permitted*");
    }
}
