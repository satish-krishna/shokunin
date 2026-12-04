using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Shokunin.Statecharts.Durable;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

public class StateEventInputTests
{
    [Fact]
    public void Seed_produces_a_JsonObject_that_round_trips_every_member()
    {
        var payload = new JsonObject { ["title"] = "widget", ["count"] = 3 };

        var data = StateEventInput.Seed("f1", "prd.approved", payload, "user:pm");

        data.Should().BeOfType<JsonObject>("workflow data must stay a JsonObject on the wire (ADR-0003)");

        var input = StateEventInput.From(data);
        input.EntityId.Should().Be("f1");
        input.Type.Should().Be("prd.approved");
        input.By.Should().Be("user:pm");
        input.Payload.Should().NotBeNull();
        JsonNode.DeepEquals(input.Payload!, payload).Should().BeTrue();
    }

    [Fact]
    public void Seed_writes_camel_cased_member_names()
    {
        var data = StateEventInput.Seed("f1", "prd.approved");

        data.Select(p => p.Key).Should().BeEquivalentTo(
            new[] { "entityId", "type", "payload", "by", "fromActivity", "isArmed", "postWriteSeq", "outcome" });
    }

    [Fact]
    public void From_defaults_fromActivity_and_isArmed_to_false_for_legacy_persisted_data()
    {
        var legacy = new JsonObject
        {
            ["entityId"] = "f1",
            ["type"] = "prd.approved",
            ["payload"] = null,
            ["by"] = null,
            ["postWriteSeq"] = null,
            ["outcome"] = null,
        };

        var input = StateEventInput.From(legacy);
        input.FromActivity.Should().BeFalse();
        input.IsArmed.Should().BeFalse();
    }

    [Fact]
    public void Seed_leaves_the_optional_members_null()
    {
        var input = StateEventInput.From(StateEventInput.Seed("f1", "prd.approved"));

        input.Payload.Should().BeNull();
        input.By.Should().BeNull();
        input.FromActivity.Should().BeFalse();
        input.IsArmed.Should().BeFalse();
        input.PostWriteSeq.Should().BeNull();
        input.Outcome.Should().BeNull();
    }

    [Fact]
    public void From_names_the_missing_member_when_entityId_is_absent()
    {
        var data = new JsonObject { ["type"] = "prd.approved" };

        var act = () => StateEventInput.From(data);

        act.Should().Throw<InvalidOperationException>().WithMessage("*entityId*");
    }

    [Fact]
    public void From_names_the_missing_member_when_type_is_absent()
    {
        var data = new JsonObject { ["entityId"] = "f1" };

        var act = () => StateEventInput.From(data);

        act.Should().Throw<InvalidOperationException>().WithMessage("*type*");
    }

    [Fact]
    public void From_names_the_missing_member_when_entityId_is_json_null()
    {
        var data = new JsonObject { ["entityId"] = null, ["type"] = "prd.approved" };

        var act = () => StateEventInput.From(data);

        act.Should().Throw<InvalidOperationException>().WithMessage("*entityId*");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(7L)]
    public void PostWriteSeq_survives_the_round_trip_as_a_number(long seq)
    {
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved"));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Transitioned, seq);

        var reread = StateEventInput.From(ctx);
        reread.PostWriteSeq.Should().Be(seq);
        ((JsonObject)ctx.Workflow.Data)["postWriteSeq"]!.GetValueKind().Should().Be(JsonValueKind.Number);
    }

    [Fact]
    public void PostWriteSeq_reads_null_from_an_absent_member_and_from_a_json_null()
    {
        StateEventInput.From(new JsonObject { ["entityId"] = "f1", ["type"] = "t" })
            .PostWriteSeq.Should().BeNull("an absent member means nothing was entered");

        StateEventInput.From(new JsonObject { ["entityId"] = "f1", ["type"] = "t", ["postWriteSeq"] = null })
            .PostWriteSeq.Should().BeNull("a JSON null means the same thing");
    }

    [Fact]
    public void Outcome_is_persisted_as_the_camelCase_enum_name_never_its_ordinal()
    {
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved"));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.DroppedUnhandled, null);

        ((JsonObject)ctx.Workflow.Data)["outcome"]!.GetValue<string>().Should().Be("droppedUnhandled");
        StateEventInput.From(ctx).Outcome.Should().Be(DispatchOutcome.DroppedUnhandled);
    }

    [Fact]
    public void Outcome_reads_null_for_an_unrecognized_name_or_numeric_ordinal_rather_than_throwing()
    {
        var unknownName = new JsonObject { ["entityId"] = "f1", ["type"] = "t", ["outcome"] = "NotAnOutcome" };
        StateEventInput.From(unknownName).Outcome.Should().BeNull();

        var numericOrdinal = new JsonObject { ["entityId"] = "f1", ["type"] = "t", ["outcome"] = 1 };
        StateEventInput.From(numericOrdinal).Outcome.Should().BeNull();
    }

    [Fact]
    public void Complete_writes_the_verdict_back_onto_the_instance_data()
    {
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved", by: "user:pm"));

        var result = StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Transitioned, 4);

        result.Should().NotBeNull();
        result.Proceed.Should().BeTrue("Complete ends the step by proceeding to the next one");

        var persisted = (JsonObject)ctx.Workflow.Data;
        persisted["postWriteSeq"]!.GetValue<long>().Should().Be(4);
        persisted["outcome"]!.GetValue<string>().Should().Be("transitioned");
        persisted["entityId"]!.GetValue<string>().Should().Be("f1", "the seeded members survive the write-back");
        persisted["by"]!.GetValue<string>().Should().Be("user:pm");
    }

    [Fact]
    public void Complete_keeps_the_workflow_data_a_JsonObject()
    {
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved"));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Failed, null);

        ctx.Workflow.Data.Should().BeOfType<JsonObject>();
    }

    [Fact]
    public void Complete_preserves_a_payload_across_the_write_back()
    {
        var payload = new JsonObject { ["title"] = "widget", ["tags"] = new JsonArray("a", "b") };
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved", payload));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Transitioned, 1);

        var reread = StateEventInput.From(ctx);
        JsonNode.DeepEquals(reread.Payload!, payload).Should().BeTrue();
    }

    private static IStepExecutionContext ContextOver(JsonObject data) =>
        new StepExecutionContext { Workflow = new WorkflowInstance { Data = data } };
}
