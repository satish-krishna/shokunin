using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The behavior every IDefinitionStore implementation must satisfy (ADR-0021's "one shared store
/// contract test... run against real servers"). Each subclass supplies a store bound to its own real
/// backend; the facts below are identical for both, which is the whole point.
/// </summary>
/// <remarks>
/// NewStore() must return a store over a FRESH, EMPTY catalog on every call. NewStoreOnSameData()
/// must return a SECOND store over the SAME data as the most recent NewStore() call — the concurrent
/// publish fact needs two independent connections/contexts pointed at one catalog, because two
/// operations on one EF context are not concurrent in any meaningful sense.
/// </remarks>
public abstract class DefinitionStoreContractTests
{
    protected abstract IDefinitionStore NewStore();

    protected abstract IDefinitionStore NewStoreOnSameData();

    private const string TextA = "{\"entityType\":\"ticket\",\"initial\":\"open\"}";
    private const string TextB = "{\"entityType\":\"ticket\",\"initial\":\"triage\"}";

    private static DefinitionDraft Draft(string id, string text, DefinitionKind kind = DefinitionKind.Statechart) =>
        new(id, kind, text, "user:pm");

    [Fact]
    public async Task First_publish_gets_version_1_and_is_active()
    {
        var store = NewStore();

        var result = await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Created.Should().BeTrue();
        result.Value.Record.Version.Should().Be(1);
        result.Value.Record.Status.Should().Be(DefinitionStatus.Active);
        result.Value.Record.ContentHash.Should().Be(DefinitionContentHash.Of(TextA));
        result.Value.Record.CreatedBy.Should().Be("user:pm");
    }

    [Fact]
    public async Task Publishing_identical_content_returns_the_existing_version_and_writes_nothing()
    {
        var store = NewStore();

        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        var second = await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        second.Value!.Created.Should().BeFalse("identical content creates nothing");
        second.Value.Record.Version.Should().Be(1);
        (await store.List(new DefinitionQuery(null, false), CancellationToken.None))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task Publishing_changed_content_increments_the_version_and_leaves_the_old_text_intact()
    {
        var store = NewStore();

        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        var second = await store.Publish(Draft("ticket", TextB), CancellationToken.None);

        second.Value!.Created.Should().BeTrue();
        second.Value.Record.Version.Should().Be(2);

        var pinned = await store.Get("ticket", 1, CancellationToken.None);
        pinned.Value!.Text.Should().Be(TextA, "an entity pinned to version 1 keeps running version 1's text");
    }

    [Fact]
    public async Task Concurrent_publishes_of_different_content_are_arbitrated_into_distinct_versions()
    {
        // The reason the unique (id, version) constraint exists. Both callers compute the same next
        // version from the same read; the WRITE decides which one gets it, and the loser recomputes.
        // A check-then-act pre-check would let both write version 1.
        var first = NewStore();
        var second = NewStoreOnSameData();

        var results = await Task.WhenAll(
            first.Publish(Draft("ticket", TextA), CancellationToken.None),
            second.Publish(Draft("ticket", TextB), CancellationToken.None));

        results.Should().OnlyContain(r => r.IsSuccess);
        results.Select(r => r.Value!.Record.Version).Should().BeEquivalentTo(new[] { 1, 2 });
    }

    [Fact]
    public async Task Latest_returns_the_newest_active_version()
    {
        var store = NewStore();

        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("ticket", TextB), CancellationToken.None);

        (await store.Latest("ticket", CancellationToken.None)).Value!.Version.Should().Be(2);
    }

    [Fact]
    public async Task Latest_of_an_unknown_id_is_NotFound()
    {
        var result = await NewStore().Latest("nothing-here", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Get_of_an_unknown_version_is_NotFound()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        var result = await store.Get("ticket", 7, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task A_deprecated_version_stays_readable_forever()
    {
        // A hard delete would strand every entity pinned to this version and fail at dispatch time,
        // far from the delete that caused it. So deprecation hides, and never removes.
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        (await store.Deprecate("ticket", 1, CancellationToken.None)).IsSuccess.Should().BeTrue();

        var read = await store.Get("ticket", 1, CancellationToken.None);
        read.IsSuccess.Should().BeTrue();
        read.Value!.Status.Should().Be(DefinitionStatus.Deprecated);
        read.Value.Text.Should().Be(TextA);
    }

    [Fact]
    public async Task Deprecate_is_idempotent()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        await store.Deprecate("ticket", 1, CancellationToken.None);
        var again = await store.Deprecate("ticket", 1, CancellationToken.None);

        again.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Deprecate_of_an_unknown_version_is_NotFound()
    {
        var result = await NewStore().Deprecate("ticket", 1, CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task List_hides_deprecated_versions_unless_asked()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Deprecate("ticket", 1, CancellationToken.None);

        (await store.List(new DefinitionQuery(null, false), CancellationToken.None))
            .Should().BeEmpty();
        (await store.List(new DefinitionQuery(null, true), CancellationToken.None))
            .Should().ContainSingle().Which.Status.Should().Be(DefinitionStatus.Deprecated);
    }

    [Fact]
    public async Task List_returns_one_row_per_id_at_its_latest_version()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("ticket", TextB), CancellationToken.None);
        await store.Publish(Draft("incident", TextA), CancellationToken.None);

        var listed = await store.List(new DefinitionQuery(null, false), CancellationToken.None);

        listed.Should().HaveCount(2);
        listed.Single(s => s.Id == "ticket").Version.Should().Be(2);
        listed.Single(s => s.Id == "incident").Version.Should().Be(1);
    }

    [Fact]
    public async Task List_filters_by_kind()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("some-workflow", TextA, DefinitionKind.Workflow), CancellationToken.None);

        var listed = await store.List(new DefinitionQuery(DefinitionKind.Workflow, false), CancellationToken.None);

        listed.Should().ContainSingle().Which.Id.Should().Be("some-workflow");
    }
}
