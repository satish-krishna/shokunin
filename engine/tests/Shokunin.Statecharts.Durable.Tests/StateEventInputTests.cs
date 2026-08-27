using System;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Durable;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Unit coverage for <see cref="StateEventInput"/>'s serialize-at-the-boundary shape (issue #30):
/// the POCO is serialized into the workflow instance's <c>JObject</c> on the way in and deserialized
/// back out in each step body, so the wire shape stays a <c>JObject</c> (ADR-0003) while the step
/// bodies hold a typed value.
/// </summary>
/// <remarks>
/// These are the facts that make the <c>PostWriteSeq</c>/<c>Outcome</c> hand-off safe under a
/// DETACHED copy. Deserializing hands each step its own instance, so a mutation that is not written
/// back is lost; the type closes that by giving those two members no accessible setter at all --
/// <see cref="StateEventInput.Complete"/> is the only writer, and it always writes back. Delete the
/// write-back inside <c>Complete</c> and <see cref="Complete_writes_the_verdict_back_onto_the_instance_data"/>
/// fails, as do the durable transition suites.
/// </remarks>
public class StateEventInputTests
{
    [Fact]
    public void Seed_produces_a_JObject_that_round_trips_every_member()
    {
        var payload = new JObject { ["title"] = "widget", ["count"] = 3 };

        var data = StateEventInput.Seed("f1", "prd.approved", payload, "user:pm");

        data.Should().BeOfType<JObject>("workflow data must stay a JObject on the wire (ADR-0003)");

        var input = StateEventInput.From(data);
        input.EntityId.Should().Be("f1");
        input.Type.Should().Be("prd.approved");
        input.By.Should().Be("user:pm");
        input.Payload.Should().NotBeNull();
        JToken.DeepEquals(input.Payload!, payload).Should().BeTrue();
    }

    [Fact]
    public void Seed_writes_camel_cased_member_names()
    {
        // The member names are the persisted contract: in-flight instance data outlives a
        // deployment, so a rename is a data migration, not a refactor.
        var data = StateEventInput.Seed("f1", "prd.approved");

        data.Properties().Select(p => p.Name).Should().BeEquivalentTo(
            new[] { "entityId", "type", "payload", "by", "postWriteSeq", "outcome" });
    }

    [Fact]
    public void Seed_leaves_the_optional_members_null()
    {
        var input = StateEventInput.From(StateEventInput.Seed("f1", "prd.approved"));

        input.Payload.Should().BeNull();
        input.By.Should().BeNull();
        input.PostWriteSeq.Should().BeNull();
        input.Outcome.Should().BeNull();
    }

    [Fact]
    public void From_names_the_missing_member_when_entityId_is_absent()
    {
        var data = new JObject { ["type"] = "prd.approved" };

        var act = () => StateEventInput.From(data);

        // The point of the named error: a malformed instance says WHICH member is missing here,
        // instead of surfacing as a NullReferenceException at an arbitrary later use site.
        act.Should().Throw<InvalidOperationException>().WithMessage("*entityId*");
    }

    [Fact]
    public void From_names_the_missing_member_when_type_is_absent()
    {
        var data = new JObject { ["entityId"] = "f1" };

        var act = () => StateEventInput.From(data);

        act.Should().Throw<InvalidOperationException>().WithMessage("*type*");
    }

    [Fact]
    public void From_names_the_missing_member_when_entityId_is_json_null()
    {
        var data = new JObject { ["entityId"] = JValue.CreateNull(), ["type"] = "prd.approved" };

        var act = () => StateEventInput.From(data);

        act.Should().Throw<InvalidOperationException>().WithMessage("*entityId*");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(7L)]
    public void PostWriteSeq_survives_the_round_trip_as_a_number(long seq)
    {
        // A real seq of 0 must stay distinguishable from "nothing was entered" -- EnterStateStep
        // treats a null PostWriteSeq as a no-op, so a 0 that read back as null would silently skip
        // the activity launch on the very first transition of an entity whose store starts at 0.
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved"));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Transitioned, seq);

        var reread = StateEventInput.From(ctx);
        reread.PostWriteSeq.Should().Be(seq);
        ((JObject)ctx.Workflow.Data)["postWriteSeq"]!.Type.Should().Be(JTokenType.Integer);
    }

    [Fact]
    public void PostWriteSeq_reads_null_from_an_absent_member_and_from_a_json_null()
    {
        StateEventInput.From(new JObject { ["entityId"] = "f1", ["type"] = "t" })
            .PostWriteSeq.Should().BeNull("an absent member means nothing was entered");

        StateEventInput.From(new JObject { ["entityId"] = "f1", ["type"] = "t", ["postWriteSeq"] = JValue.CreateNull() })
            .PostWriteSeq.Should().BeNull("a JSON null means the same thing");
    }

    [Fact]
    public void Outcome_is_persisted_as_the_enum_name_never_its_ordinal()
    {
        // An ordinal makes reordering DispatchOutcome a silent misreading of every in-flight
        // instance, and workflow data outlives a deployment.
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved"));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.DroppedUnhandled, null);

        ((JObject)ctx.Workflow.Data)["outcome"]!.Value<string>().Should().Be("DroppedUnhandled");
        StateEventInput.From(ctx).Outcome.Should().Be(DispatchOutcome.DroppedUnhandled);
    }

    [Fact]
    public void Outcome_reads_null_for_an_unrecognized_name_rather_than_throwing()
    {
        // StatechartDispatcher reads this member off a COMPLETED instance and falls back to
        // DispatchOutcome.Error on null. A corrupt member must degrade to that fallback, not throw
        // out of the dispatch call and turn a soft degrade into a failed command.
        var data = new JObject { ["entityId"] = "f1", ["type"] = "t", ["outcome"] = "NotAnOutcome" };

        StateEventInput.From(data).Outcome.Should().BeNull();
    }

    [Fact]
    public void Complete_writes_the_verdict_back_onto_the_instance_data()
    {
        // THE guard fact. From() hands back a DETACHED copy, so a verdict written on that copy is
        // lost unless it also lands on ctx.Workflow.Data. Complete is the only member that can set
        // PostWriteSeq/Outcome at all, and it always writes back -- remove the write-back and this
        // fails, along with every durable transition suite.
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved", by: "user:pm"));

        var result = StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Transitioned, 4);

        result.Should().NotBeNull();
        result.Proceed.Should().BeTrue("Complete ends the step by proceeding to the next one");

        var persisted = (JObject)ctx.Workflow.Data;
        persisted["postWriteSeq"]!.Value<long>().Should().Be(4);
        persisted["outcome"]!.Value<string>().Should().Be("Transitioned");
        persisted["entityId"]!.Value<string>().Should().Be("f1", "the seeded members survive the write-back");
        persisted["by"]!.Value<string>().Should().Be("user:pm");
    }

    [Fact]
    public void Complete_keeps_the_workflow_data_a_JObject()
    {
        // The Mongo adapter's amended WorkflowInstance.Data serializer throws for anything that is
        // not a JObject, so a write-back that assigned the POCO would fail EVERY dispatch on Mongo
        // and pass silently on EF/Postgres -- the exact defect ADR-0032 records.
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved"));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Failed, null);

        ctx.Workflow.Data.Should().BeOfType<JObject>();
    }

    [Fact]
    public void Complete_preserves_a_payload_across_the_write_back()
    {
        var payload = new JObject { ["title"] = "widget", ["tags"] = new JArray("a", "b") };
        var ctx = ContextOver(StateEventInput.Seed("f1", "prd.approved", payload));

        StateEventInput.From(ctx).Complete(ctx, DispatchOutcome.Transitioned, 1);

        var reread = StateEventInput.From(ctx);
        JToken.DeepEquals(reread.Payload!, payload).Should().BeTrue();
    }

    private static IStepExecutionContext ContextOver(JObject data) =>
        new StepExecutionContext { Workflow = new WorkflowInstance { Data = data } };
}
