using System;
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Corvus.Text.Json;
using Corvus.Text.Json.JMESPath;
using Corvus.Text.Json.JsonPath;
using FluentAssertions;
using Shokunin.Workflows.Json;
using Xunit;
using CorvusJsonElement = Corvus.Text.Json.JsonElement;
using CorvusJsonValueKind = Corvus.Text.Json.JsonValueKind;

namespace Shokunin.Workflows.Tests;

public class StjFoundationTests
{
    private enum SampleDecision
    {
        Approve,
        Reject,
        NeedsReview,
    }

    private sealed class SampleDto
    {
        [JsonRequired]
        public string Id { get; set; } = default!;
        public SampleDecision Decision { get; set; }
    }

    [Fact]
    public void ShokuninJsonOptions_serializes_camelCase_properties_and_string_enums()
    {
        var json = JsonSerializer.Serialize(
            new SampleDto { Id = "x1", Decision = SampleDecision.NeedsReview },
            ShokuninJsonOptions.Default);

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("id").GetString().Should().Be("x1");
        doc.RootElement.GetProperty("decision").GetString().Should().Be("needsReview");
    }

    [Fact]
    public void ShokuninJsonOptions_rejects_numeric_enum_values()
    {
        var act = () => JsonSerializer.Deserialize<SampleDto>(
            """{"id":"x1","decision":1}""",
            ShokuninJsonOptions.Default);

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void DefinitionLoader_rejects_missing_and_explicit_null_required_properties()
    {
        var missing = () => JsonSerializer.Deserialize<SampleDto>(
            """{"decision":"approve"}""",
            ShokuninJsonOptions.DefinitionLoader);
        missing.Should().Throw<System.Text.Json.JsonException>();

        var explicitNull = () => JsonSerializer.Deserialize<SampleDto>(
            """{"id":null,"decision":"approve"}""",
            ShokuninJsonOptions.DefinitionLoader);
        explicitNull.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void JsonNodeMerge_merges_objects_replaces_arrays_and_clones_parented_nodes()
    {
        var target = new JsonObject
        {
            ["nested"] = new JsonObject { ["a"] = 1, ["b"] = 2 },
            ["tags"] = new JsonArray("old1", "old2"),
            ["keep"] = "yes",
        };
        var source = new JsonObject
        {
            ["nested"] = new JsonObject { ["b"] = 20, ["c"] = 30 },
            ["tags"] = new JsonArray("new1"),
            ["cleared"] = null,
        };

        JsonNodeMerge.MergeReplaceArrays(target, source);

        target["nested"]!["a"]!.GetValue<int>().Should().Be(1);
        target["nested"]!["b"]!.GetValue<int>().Should().Be(20);
        target["nested"]!["c"]!.GetValue<int>().Should().Be(30);
        target["tags"]!.AsArray().Count.Should().Be(1);
        target["tags"]![0]!.GetValue<string>().Should().Be("new1");
        target["keep"]!.GetValue<string>().Should().Be("yes");
        target.ContainsKey("cleared").Should().BeTrue();
        target["cleared"].Should().BeNull();
        // Source remains untouched and detached from target
        source["tags"]!.Parent.Should().BeSameAs(source);
    }

    [Fact]
    public void Corvus_JsonPath_distinguishes_present_null_from_absent()
    {
        using var doc = ParseCorvus(new JsonObject { ["value"] = null, ["order"] = new JsonObject { ["total"] = 42 } });
        var root = doc.RootElement;

        using var present = JsonPathEvaluator.Default.QueryNodes("$.value", root);
        present.Count.Should().Be(1);
        present[0].ValueKind.Should().Be(CorvusJsonValueKind.Null);

        using var absent = JsonPathEvaluator.Default.QueryNodes("$.missing", root);
        absent.Count.Should().Be(0);

        using var nested = JsonPathEvaluator.Default.QueryNodes("$.order.total", root);
        nested.Count.Should().Be(1);
        nested[0].GetRawText().Should().Be("42");
    }

    [Fact]
    public void Corvus_JMESPath_evaluates_projections_functions_and_root_ref()
    {
        var data = new JsonObject
        {
            ["order"] = new JsonObject { ["total"] = 99 },
            ["items"] = new JsonArray
            {
                new JsonObject { ["price"] = 5 },
                new JsonObject { ["price"] = 6 },
            },
        };

        using var doc = ParseCorvus(data);
        using var workspace = JsonWorkspace.Create();
        var root = doc.RootElement;

        var len = JMESPathEvaluator.Default.Search("length(items)", root, workspace);
        len.GetRawText().Should().Be("2");

        var prices = JMESPathEvaluator.Default.Search("items[*].price", root, workspace);
        JsonNode.Parse(prices.GetRawText())!.AsArray().Count.Should().Be(2);

        // Standard JMESPath multi-select hash + filter expression
        var filtered = JMESPathEvaluator.Default.Search("items[?price > `5`].{p: price}", root, workspace);
        var arr = JsonNode.Parse(filtered.GetRawText())!.AsArray();
        arr.Count.Should().Be(1);
        arr[0]!["p"]!.GetValue<int>().Should().Be(6);
    }

    private static ParsedJsonDocument<CorvusJsonElement> ParseCorvus(JsonObject obj)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            obj.WriteTo(writer);
        }
        return ParsedJsonDocument<CorvusJsonElement>.Parse(buffer.WrittenMemory);
    }
}
