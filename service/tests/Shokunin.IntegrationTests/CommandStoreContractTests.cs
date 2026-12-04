using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The behavior every ICommandStore implementation must satisfy (ADR-0021's "one shared store contract
/// test... run against real servers"). Each subclass supplies a store bound to its own real backend;
/// the facts below are identical for both, which is the whole point.
/// </summary>
/// <remarks>
/// NewStore() must return a store over a FRESH, EMPTY commands table on every call. NewStoreOnSameData()
/// must return a FURTHER store over that same data -- a second connection/context, not a second table --
/// which is what makes Two_concurrent_claims_of_one_pending_row_yield_exactly_one_winner genuinely
/// concurrent rather than two single-threaded stores that happen not to collide. A single EF DbContext
/// is not safe for two overlapping operations, so reusing one NewStore() instance for both halves of that
/// fact throws NpgsqlOperationInProgressException instead of proving anything about TryClaim.
/// </remarks>
public abstract class CommandStoreContractTests
{
    protected abstract ICommandStore NewStore();

    protected abstract ICommandStore NewStoreOnSameData();

    private static readonly DateTime Created = new(2026, 8, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Resolved = new(2026, 8, 25, 12, 0, 5, DateTimeKind.Utc);

    private static CommandRecord Pending(string commandId = "cmd-1", string entityId = "E1") => new(
        commandId, entityId, "prd.approved", "fingerprint-a", PreDispatchSeq: 3,
        CommandStatus.Pending, Detail: null, Created, ResolvedUtc: null);

    [Fact]
    public async Task Read_of_an_unsubmitted_id_is_null() =>
        (await NewStore().Read("never-sent", CancellationToken.None)).Should().BeNull();

    [Fact]
    public async Task A_created_command_reads_back_field_for_field()
    {
        var store = NewStore();

        (await store.Create(Pending(), CancellationToken.None)).IsSuccess.Should().BeTrue();

        var read = await store.Read("cmd-1", CancellationToken.None);
        read.Should().NotBeNull();
        read!.CommandId.Should().Be("cmd-1");
        read.EntityId.Should().Be("E1");
        read.EventType.Should().Be("prd.approved");
        read.Fingerprint.Should().Be("fingerprint-a");
        read.PreDispatchSeq.Should().Be(3);
        read.Status.Should().Be(CommandStatus.Pending);
        read.Detail.Should().BeNull();
        read.CreatedUtc.Should().Be(Created);
        read.CreatedUtc.Kind.Should().Be(DateTimeKind.Utc, "a stored timestamp that reads back as Unspecified silently shifts by the server's offset");
        read.ResolvedUtc.Should().BeNull();
    }

    /// <summary>The idempotency arbiter itself. Two concurrent first-uses of one command id must not
    /// both land; the loser re-reads and takes the replay path, which is only possible if this is a
    /// modeled Conflict rather than an overwrite or an exception.</summary>
    [Fact]
    public async Task A_duplicate_command_id_is_a_Conflict_and_does_not_overwrite()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        var second = await store.Create(
            Pending() with { Fingerprint = "fingerprint-b", EventType = "something.else" },
            CancellationToken.None);

        second.IsSuccess.Should().BeFalse();
        second.Error!.Kind.Should().Be(ErrorKind.Conflict);

        var read = await store.Read("cmd-1", CancellationToken.None);
        read!.Fingerprint.Should().Be("fingerprint-a", "the first submission's row must survive intact");
        read.EventType.Should().Be("prd.approved");
    }

    [Fact]
    public async Task Resolve_moves_the_row_to_its_terminal_status()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        var resolved = await store.Resolve(
            "cmd-1", CommandStatus.Applied, detail: null, Resolved, CancellationToken.None);

        resolved.IsSuccess.Should().BeTrue();
        var read = await store.Read("cmd-1", CancellationToken.None);
        read!.Status.Should().Be(CommandStatus.Applied);
        read.ResolvedUtc.Should().Be(Resolved);
        read.ResolvedUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public async Task Resolve_carries_a_detail_message()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        await store.Resolve("cmd-1", CommandStatus.Error, "the entity moved", Resolved, CancellationToken.None);

        (await store.Read("cmd-1", CancellationToken.None))!.Detail.Should().Be("the entity moved");
    }

    [Fact]
    public async Task Resolve_is_idempotent()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        await store.Resolve("cmd-1", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        var again = await store.Resolve("cmd-1", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        again.IsSuccess.Should().BeTrue("a retried resolve must not become a spurious NotFound");
    }

    [Fact]
    public async Task Resolve_of_an_unknown_id_is_NotFound()
    {
        var result = await NewStore().Resolve(
            "never-sent", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Every_status_round_trips_by_name()
    {
        // Proves every CommandStatus member survives Resolve -> Read intact. It does NOT prove the
        // stored representation is the enum's name rather than its ordinal, because both the write and
        // the read go through the same CommandStatus values here -- a store that persisted the ordinal
        // would pass this fact identically. That guarantee is each subclass's own
        // Status_is_persisted_as_the_enum_name_not_its_ordinal fact, which reads the raw stored value.
        foreach (var status in Enum.GetValues<CommandStatus>())
        {
            var store = NewStore();
            await store.Create(Pending(), CancellationToken.None);
            await store.Resolve("cmd-1", status, null, Resolved, CancellationToken.None);

            (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(status);
        }
    }

    /// <summary>Critical Finding 1's fix: TryClaim moves a Pending row to InFlight.</summary>
    [Fact]
    public async Task TryClaim_moves_a_pending_row_to_in_flight()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);

        var claimed = await store.TryClaim("cmd-1", Resolved, Created, CancellationToken.None);

        claimed.IsSuccess.Should().BeTrue();
        claimed.Value.Should().BeTrue();
        (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(CommandStatus.InFlight);
    }

    [Fact]
    public async Task TryClaim_of_an_unknown_id_is_NotFound()
    {
        var result = await NewStore().TryClaim("never-sent", Resolved, Created, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    /// <summary>A row already InFlight with a claim that is not yet stale must not be claimable a
    /// second time -- this is the mutual exclusion the whole fix depends on.</summary>
    [Fact]
    public async Task TryClaim_does_not_reclaim_a_fresh_in_flight_row()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        (await store.TryClaim("cmd-1", Created, Created.AddSeconds(-1), CancellationToken.None))
            .Value.Should().BeTrue();

        // reclaimStaleClaimsBefore == the first claim's own timestamp: not strictly before it, so the
        // first claim is not stale.
        var second = await store.TryClaim("cmd-1", Resolved, Created, CancellationToken.None);

        second.IsSuccess.Should().BeTrue();
        second.Value.Should().BeFalse("the row is already InFlight and its claim has not gone stale");
    }

    /// <summary>The bounded-staleness recovery for an InFlight row a crashed process abandoned: a claim
    /// older than the caller's staleness threshold is reclaimable, so the row does not stay InFlight
    /// forever with nobody able to progress it.</summary>
    [Fact]
    public async Task TryClaim_reclaims_a_stale_in_flight_row()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        await store.TryClaim("cmd-1", Created, Created.AddSeconds(-1), CancellationToken.None);

        var reclaimed = await store.TryClaim(
            "cmd-1", Resolved, Created.AddSeconds(1), CancellationToken.None);

        reclaimed.IsSuccess.Should().BeTrue();
        reclaimed.Value.Should().BeTrue(
            "a claim older than the reclaim threshold is presumed abandoned by a crashed process");
        (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(CommandStatus.InFlight);
    }

    /// <summary>The idempotency arbiter for TryClaim itself, matching
    /// A_duplicate_command_id_is_a_Conflict_and_does_not_overwrite's role for Create: two concurrent
    /// claims of one Pending row must not both win, or Critical Finding 1's race reopens one layer
    /// down inside TryClaim's own implementation.</summary>
    [Fact]
    public async Task Two_concurrent_claims_of_one_pending_row_yield_exactly_one_winner()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        var second = NewStoreOnSameData();

        var claims = await Task.WhenAll(
            store.TryClaim("cmd-1", Created, Created.AddSeconds(-1), CancellationToken.None),
            second.TryClaim("cmd-1", Created, Created.AddSeconds(-1), CancellationToken.None));

        claims.Count(c => c.IsSuccess && c.Value).Should().Be(1, "exactly one concurrent claim may win");
        (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(CommandStatus.InFlight);
    }

    /// <summary>Important Finding 6's fix: once a command has resolved, a later Resolve call is a
    /// no-op rather than a contradicting overwrite -- a late lock-timeout catch racing an earlier
    /// successful resolve, for example, must not flip a terminal Applied back to Error.</summary>
    [Fact]
    public async Task Resolve_refuses_to_move_a_row_out_of_a_terminal_status()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        await store.Resolve("cmd-1", CommandStatus.Applied, "first", Resolved, CancellationToken.None);

        var overwritten = await store.Resolve(
            "cmd-1", CommandStatus.Error, "late resolve", Resolved.AddSeconds(1), CancellationToken.None);

        overwritten.IsSuccess.Should().BeTrue("a late resolve of an already-terminal row is a no-op, not a failure");
        var read = await store.Read("cmd-1", CancellationToken.None);
        read!.Status.Should().Be(CommandStatus.Applied, "a terminal status must never be overwritten by a later resolve");
        read.Detail.Should().Be("first");
    }

    [Fact]
    public async Task Commands_are_addressed_globally_rather_than_per_entity()
    {
        // The command id is the primary key on its own, because /v1/commands/{id} addresses one thing.
        // Reusing an id under a different entity must therefore still collide.
        var store = NewStore();
        await store.Create(Pending(commandId: "shared", entityId: "E1"), CancellationToken.None);

        var second = await store.Create(
            Pending(commandId: "shared", entityId: "E2"), CancellationToken.None);

        second.Error!.Kind.Should().Be(ErrorKind.Conflict);
    }

    [Fact]
    public async Task PayloadJson_and_Actor_round_trip_through_create_and_read()
    {
        var store = NewStore();
        var record = Pending() with
        {
            PayloadJson = "{\"requester\":\"alice\"}",
            Actor = "user:alice",
        };

        (await store.Create(record, CancellationToken.None)).IsSuccess.Should().BeTrue();

        var read = await store.Read("cmd-1", CancellationToken.None);
        read.Should().NotBeNull();
        read!.PayloadJson.Should().Be("{\"requester\":\"alice\"}");
        read.Actor.Should().Be("user:alice");
    }

    [Fact]
    public async Task Defer_moves_in_flight_command_to_deferred_and_allows_reclaim_and_resolve()
    {
        var store = NewStore();
        await store.Create(Pending(), CancellationToken.None);
        (await store.TryClaim("cmd-1", Created, Created.AddSeconds(-1), CancellationToken.None))
            .Value.Should().BeTrue();

        (await store.Defer("cmd-1", CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(CommandStatus.Deferred);

        // A Deferred row is immediately claimable without waiting for stale-claim expiry.
        var reclaimed = await store.TryClaim("cmd-1", Resolved, Created.AddSeconds(-1), CancellationToken.None);
        reclaimed.IsSuccess.Should().BeTrue();
        reclaimed.Value.Should().BeTrue();

        // Defer again, then Resolve directly from Deferred to terminal.
        (await store.Defer("cmd-1", CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await store.Resolve("cmd-1", CommandStatus.Applied, null, Resolved, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(CommandStatus.Applied);

        // Defer refuses to move a row out of a terminal status.
        (await store.Defer("cmd-1", CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await store.Read("cmd-1", CancellationToken.None))!.Status.Should().Be(CommandStatus.Applied);
    }

    [Fact]
    public async Task ListDeferred_and_ListAllDeferred_return_only_deferred_rows_in_FIFO_order()
    {
        var store = NewStore();
        await store.Create(Pending("cmd-b", "E1") with { CreatedUtc = Created.AddSeconds(2) }, CancellationToken.None);
        await store.Create(Pending("cmd-a", "E1") with { CreatedUtc = Created.AddSeconds(1) }, CancellationToken.None);
        await store.Create(Pending("cmd-tie-B", "E1") with { CreatedUtc = Created.AddSeconds(1) }, CancellationToken.None);
        await store.Create(Pending("cmd-other", "E2") with { CreatedUtc = Created }, CancellationToken.None);
        await store.Create(Pending("cmd-applied", "E1") with { CreatedUtc = Created }, CancellationToken.None);

        await store.Defer("cmd-b", CancellationToken.None);
        await store.Defer("cmd-a", CancellationToken.None);
        await store.Defer("cmd-tie-B", CancellationToken.None);
        await store.Defer("cmd-other", CancellationToken.None);
        await store.Resolve("cmd-applied", CommandStatus.Applied, null, Resolved, CancellationToken.None);

        var forE1 = await store.ListDeferred("E1", CancellationToken.None);
        forE1.Select(c => c.CommandId).Should().ContainInOrder("cmd-a", "cmd-tie-B", "cmd-b");
        forE1.Should().HaveCount(3);

        var all = await store.ListAllDeferred(CancellationToken.None);
        all.Select(c => c.CommandId).Should().ContainInOrder("cmd-other", "cmd-a", "cmd-tie-B", "cmd-b");
        all.Should().HaveCount(4);
    }
}
