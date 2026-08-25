using System;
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
/// <remarks>NewStore() must return a store over a FRESH, EMPTY commands table on every call.</remarks>
public abstract class CommandStoreContractTests
{
    protected abstract ICommandStore NewStore();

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
}
