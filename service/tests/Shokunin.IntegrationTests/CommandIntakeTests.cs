using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The end-to-end proof for command intake, on both persistence providers. Slice 2's finding was that
/// Postgres-only coverage hid a total Mongo failure for the entire life of a subsystem; a
/// Postgres-only suite here would be the same mistake with the same excuse.
/// </summary>
/// <remarks>
/// Every fact in a subclass shares one host and one database, so each uses a distinct entity id and a
/// distinct command id. No fact here polls: Dispatch runs the transition synchronously under the
/// entity lock, so by the time the POST returns, the row has been resolved.
/// </remarks>
public abstract class CommandIntakeTests
{
    protected abstract Task<(HttpClient Client, IServiceProvider Services)> NewHost();

    private static async Task PublishFeatureChartAndStubs(HttpClient client, IServiceProvider services) =>
        await StatechartFixtures.PublishFeatureChartAndStubs(client, services);

    private static async Task CreateEntity(HttpClient client, string id, string riskLevel = "low")
    {
        var created = await client.PostAsJsonAsync("/v1/entities", new
        {
            id,
            definitionId = "feature-statechart",
            data = new { title = "intake", riskLevel }
        });
        created.IsSuccessStatusCode.Should().BeTrue();
    }

    private static Task<HttpResponseMessage> Submit(
        HttpClient client, string entityId, string commandId, string @event, object? payload = null) =>
        client.PostAsJsonAsync($"/v1/entities/{entityId}/commands", new { commandId, @event, payload });

    [Fact]
    public async Task An_applied_command_advances_the_entity_and_reports_applied()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-APPLY");

        var response = await Submit(client, "CMD-APPLY", "cmd-apply-1", "prd.approved");

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        response.Headers.Location!.ToString().Should().Be("/v1/commands/cmd-apply-1");

        var command = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-apply-1");
        command.GetProperty("status").GetString().Should().Be("applied");
        command.GetProperty("entityId").GetString().Should().Be("CMD-APPLY");
        command.GetProperty("event").GetString().Should().Be("prd.approved");

        var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-APPLY");
        entity.GetProperty("state").GetString().Should().Be("build");
    }

    /// <summary>
    /// The idempotency proof, asserted on the TRANSITION LOG rather than on two 202s. Two identical
    /// POSTs both answering 202 is satisfied equally well by a replay short-circuit that does not exist
    /// and an event applied twice; only the transition count can tell those apart, which is the whole
    /// lesson Slice 2 recorded about walks that cannot fail.
    /// </summary>
    /// <remarks>
    /// The command under test is submitted from "build", against "build.failed" -- a SELF-LOOP
    /// ("build.failed": [{ "to": "build" }]) -- rather than from "plan" against "prd.approved". A
    /// mutation check proved "prd.approved" is the wrong event to use here: it moves "plan" to
    /// "build", and "build" does not handle "prd.approved" at all, so a naive re-dispatch of a
    /// replayed "prd.approved" lands on DroppedUnhandled and writes no second transition -- the
    /// transition count stays 1 even with the replay short-circuit deleted, and the fact passes for
    /// the wrong reason. A self-looping event stays valid in the state it lands in, so a genuine
    /// double-dispatch is visible as a second transition into the SAME state, which is exactly the
    /// failure mode this fact exists to catch.
    /// </remarks>
    [Fact]
    public async Task A_replayed_command_is_applied_exactly_once()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-REPLAY");

        // Move the entity into "build" first, under its own command id, so the replay under test
        // targets a self-looping event.
        var setup = await Submit(client, "CMD-REPLAY", "cmd-replay-setup", "prd.approved");
        setup.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var first = await Submit(client, "CMD-REPLAY", "cmd-replay-1", "build.failed");
        var second = await Submit(client, "CMD-REPLAY", "cmd-replay-1", "build.failed");

        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        second.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-REPLAY/transitions");
        transitions.GetArrayLength().Should().Be(
            2, "a replayed command id must not dispatch a second time (1 setup transition + 1 "
            + "build.failed transition, never a second build.failed)");
        transitions[1].GetProperty("event").GetString().Should().Be("build.failed");
    }

    [Fact]
    public async Task Reusing_a_command_id_for_different_content_is_a_conflict()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-REUSE");

        await Submit(client, "CMD-REUSE", "cmd-reuse-1", "prd.approved");
        var reused = await Submit(client, "CMD-REUSE", "cmd-reuse-1", "something.else");

        reused.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task An_unhandled_event_is_recorded_rather_than_silently_dropped()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-UNHANDLED");

        var response = await Submit(client, "CMD-UNHANDLED", "cmd-unhandled-1", "totally.unhandled");

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var command = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-unhandled-1");
        command.GetProperty("status").GetString().Should().Be("dropped_unhandled");
        command.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-UNHANDLED/transitions");
        transitions.GetArrayLength().Should().Be(0, "an unhandled event writes nothing");
    }

    /// <summary>The reserved-prefix guard, asserted on the ENTITY as well as the status code: a 400
    /// that still marked the entity Failed would be worse than no guard, because the caller would
    /// believe nothing happened.</summary>
    [Fact]
    public async Task A_reserved_event_type_is_rejected_and_touches_nothing()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-RESERVED");

        var response = await Submit(client, "CMD-RESERVED", "cmd-reserved-1", ActivityConventions.FailedEvent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var entity = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-RESERVED");
        entity.GetProperty("status").GetString().Should().Be("WaitingOnHuman", "the entity must be untouched");
        entity.GetProperty("seq").GetInt64().Should().Be(0);

        var command = await client.GetAsync("/v1/commands/cmd-reserved-1");
        command.StatusCode.Should().Be(
            HttpStatusCode.NotFound, "a rejected submission must leave no durable receipt");
    }

    [Fact]
    public async Task A_command_against_an_unknown_entity_is_a_404_and_writes_nothing()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);

        var response = await Submit(client, "NO-SUCH-ENTITY", "cmd-ghost-1", "prd.approved");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/v1/commands/cmd-ghost-1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_unknown_command_id_is_a_404() =>
        (await (await NewHost()).Client.GetAsync("/v1/commands/never-submitted"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

    /// <summary>
    /// The seq guard on pending recovery. The pending row is written directly through ICommandStore --
    /// simulating a process that died between Create and Resolve -- and the entity is then advanced by
    /// an independent dispatch, so a resubmission must resolve the row to error rather than re-apply an
    /// event whose fate is unknowable.
    /// </summary>
    [Fact]
    public async Task A_pending_command_whose_entity_moved_resolves_to_error_without_re_applying()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-STALE");

        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICommandStore>();
        var fingerprint = CommandFingerprint.Of("CMD-STALE", "prd.approved", null);
        await store.Create(
            new CommandRecord(
                "cmd-stale-1", "CMD-STALE", "prd.approved", fingerprint, PreDispatchSeq: 0,
                CommandStatus.Pending, null, DateTime.UtcNow, null),
            default);

        // Move the entity out from under the pending row, in-process.
        var dispatcher = services.GetRequiredService<IStatechartDispatcher>();
        await dispatcher.Dispatch("CMD-STALE", new StateEvent("prd.approved", By: "tester"));

        var resubmitted = await Submit(client, "CMD-STALE", "cmd-stale-1", "prd.approved");

        resubmitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var command = await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-stale-1");
        command.GetProperty("status").GetString().Should().Be("error");
        command.GetProperty("detail").GetString().Should().Contain("indeterminate");

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-STALE/transitions");
        transitions.GetArrayLength().Should().Be(
            1, "the pending command must not have been re-applied on top of the dispatch that moved the entity");
    }

    /// <summary>The other arm of the seq guard: an entity that has NOT moved is safe to re-dispatch,
    /// so a client retry recovers a row a crash left pending.</summary>
    [Fact]
    public async Task A_pending_command_whose_entity_has_not_moved_is_re_dispatched()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-RESUME");

        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICommandStore>();
        var fingerprint = CommandFingerprint.Of("CMD-RESUME", "prd.approved", null);
        await store.Create(
            new CommandRecord(
                "cmd-resume-1", "CMD-RESUME", "prd.approved", fingerprint, PreDispatchSeq: 0,
                CommandStatus.Pending, null, DateTime.UtcNow, null),
            default);

        var resubmitted = await Submit(client, "CMD-RESUME", "cmd-resume-1", "prd.approved");

        resubmitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.GetFromJsonAsync<JsonElement>("/v1/commands/cmd-resume-1"))
            .GetProperty("status").GetString().Should().Be("applied");
        (await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-RESUME"))
            .GetProperty("state").GetString().Should().Be("build");
    }

    /// <summary>The actor comes from ICurrentUser, never the body, so a caller cannot forge the value
    /// that lands in the audit log. With AllowActorHeader off, the actor is null and the transition
    /// records no attribution -- which is the honest answer, not a bug.</summary>
    [Fact]
    public async Task The_transition_is_attributed_to_the_ambient_caller_not_the_body()
    {
        var (client, services) = await NewHost();
        await PublishFeatureChartAndStubs(client, services);
        await CreateEntity(client, "CMD-ACTOR");

        await Submit(client, "CMD-ACTOR", "cmd-actor-1", "prd.approved", new { by = "user:forged" });

        var transitions = await client.GetFromJsonAsync<JsonElement>("/v1/entities/CMD-ACTOR/transitions");
        transitions[0].GetProperty("by").ValueKind.Should().Be(
            JsonValueKind.Null, "an unauthenticated caller is unattributed, and the body cannot claim otherwise");
    }
}

public class PostgresCommandIntakeTests : CommandIntakeTests, IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost() =>
        Task.FromResult((_factory.CreateClient(), _factory.Services));
}

public class MongoCommandIntakeTests : CommandIntakeTests, IAsyncLifetime
{
    private readonly MongoAppFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();

    public Task DisposeAsync() => _factory.DisposeAsync();

    protected override Task<(HttpClient, IServiceProvider)> NewHost() =>
        Task.FromResult((_factory.CreateClient(), _factory.Services));
}
