using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Tests;

/// <summary>
/// The in-memory adapter's own IEntityQuery facts. The cross-provider behavior suite
/// (EntityQueryContractTests) covers the real backends; this proves the in-memory implementation
/// agrees with them, so a runtime test written against InMemoryEntityStore does not meet a
/// NotImplementedException.
/// </summary>
public class InMemoryEntityQueryTests
{
    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (InMemoryEntityStore Store, InMemoryEntityQuery Query) NewPair(
        params (string Id, string Type, string State, EntityStatus Status, int MinutesOld)[] seed)
    {
        var store = new InMemoryEntityStore();
        foreach (var s in seed)
        {
            store.Create(new EntityInstance
            {
                Id = s.Id,
                EntityType = s.Type,
                DefinitionId = "d",
                DefinitionVersion = 1,
                State = s.State,
                Status = s.Status,
                Data = new JsonObject(),
                Seq = 0,
                CreatedUtc = Base.AddMinutes(s.MinutesOld)
            });
        }

        return (store, new InMemoryEntityQuery(store));
    }

    private static EntityQuery Q(
        string? type = null,
        string? state = null,
        EntityStatus? status = null,
        EntitySort sort = EntitySort.CreatedUtc,
        SortOrder order = SortOrder.Desc,
        EntityKey? after = null,
        int limit = 50) => new(type, state, status, sort, order, after, limit);

    [Fact]
    public async Task Newest_first_is_the_default_order()
    {
        var (_, q) = NewPair(
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("b", "t", "s", EntityStatus.InProgress, 3),
            ("c", "t", "s", EntityStatus.InProgress, 2));

        var page = await q.Query(Q(), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("b", "c", "a");
    }

    [Fact]
    public async Task Filters_are_exact_match_and_compose()
    {
        var (_, q) = NewPair(
            ("a", "kata", "plan", EntityStatus.InProgress, 1),
            ("b", "kata", "done", EntityStatus.Completed, 2),
            ("c", "triage", "plan", EntityStatus.InProgress, 3));

        var byType = await q.Query(Q(type: "kata"), CancellationToken.None);
        byType.Items.Select(e => e.Id).Should().BeEquivalentTo(new[] { "a", "b" });

        var byBoth = await q.Query(Q(type: "kata", state: "plan"), CancellationToken.None);
        byBoth.Items.Select(e => e.Id).Should().Equal("a");

        var byStatus = await q.Query(Q(status: EntityStatus.Completed), CancellationToken.None);
        byStatus.Items.Select(e => e.Id).Should().Equal("b");
    }

    [Fact]
    public async Task A_full_keyset_walk_equals_an_unpaged_read()
    {
        var (_, q) = NewPair(
            Enumerable.Range(0, 7)
                .Select(i => ($"e{i}", "t", "s", EntityStatus.InProgress, i))
                .ToArray());

        var unpaged = await q.Query(Q(limit: 50), CancellationToken.None);

        var walked = new List<string>();
        EntityKey? after = null;
        do
        {
            var page = await q.Query(Q(after: after, limit: 3), CancellationToken.None);
            walked.AddRange(page.Items.Select(e => e.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().Equal(unpaged.Items.Select(e => e.Id));
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Ties_on_the_sort_field_do_not_break_the_walk()
    {
        // Every entity shares one CreatedUtc to the tick. A single-field cursor passes the walk test
        // above and loses rows here; only the (CreatedUtc, Id) composite survives.
        var (_, q) = NewPair(
            ("a", "t", "s", EntityStatus.InProgress, 5),
            ("b", "t", "s", EntityStatus.InProgress, 5),
            ("c", "t", "s", EntityStatus.InProgress, 5),
            ("d", "t", "s", EntityStatus.InProgress, 5),
            ("e", "t", "s", EntityStatus.InProgress, 5));

        var walked = new List<string>();
        EntityKey? after = null;
        do
        {
            var page = await q.Query(Q(after: after, limit: 2), CancellationToken.None);
            walked.AddRange(page.Items.Select(e => e.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().HaveCount(5);
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Next_is_null_on_the_final_page()
    {
        var (_, q) = NewPair(("a", "t", "s", EntityStatus.InProgress, 1));

        var page = await q.Query(Q(limit: 50), CancellationToken.None);

        page.Items.Should().HaveCount(1);
        page.Next.Should().BeNull();
    }

    [Fact]
    public async Task Id_sort_is_ordinal()
    {
        // Ordinal is what COLLATE "C" and Mongo binary ordering both reduce to: "B" (0x42) sorts
        // before "a" (0x61). A locale collation such as en_US.utf8 puts "a" first instead. These
        // strings are load-bearing -- punctuation-based ids ("A-b"/"Ab") sort identically under both
        // collations on some Postgres builds and would prove nothing.
        var (_, q) = NewPair(
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("B", "t", "s", EntityStatus.InProgress, 2),
            ("b", "t", "s", EntityStatus.InProgress, 3));

        var page = await q.Query(Q(sort: EntitySort.Id, order: SortOrder.Asc), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("B", "a", "b");
    }

    [Fact]
    public async Task A_cursor_naming_an_absent_row_still_advances()
    {
        // `After` is the exclusive lower bound in the requested order, NOT a pointer to a row that
        // must still exist. A positional implementation resolves an absent row to "not found" and
        // silently restarts at the first page, which makes a paging client loop forever.
        var (_, q) = NewPair(
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("b", "t", "s", EntityStatus.InProgress, 2),
            ("c", "t", "s", EntityStatus.InProgress, 3));

        var absent = new EntityKey(Base.AddMinutes(2), "zzz-never-created");

        var page = await q.Query(Q(after: absent), CancellationToken.None);

        // Default order is CreatedUtc descending: the absent cursor sits at minute 2, so only the
        // minute-1 entity is strictly after it. A positional implementation returns b, c, a here.
        page.Items.Select(e => e.Id).Should().Equal("a");
    }

    [Fact]
    public async Task ParentId_RootOnly_SummarizeChildren_and_ListParentIds_work_in_memory()
    {
        var store = new InMemoryEntityStore();
        var query = new InMemoryEntityQuery(store);

        store.Create(new EntityInstance
        {
            Id = "root-1",
            EntityType = "container",
            DefinitionId = "d",
            DefinitionVersion = 1,
            State = "idle",
            Status = EntityStatus.WaitingOnHuman,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = Base.AddMinutes(1),
        });
        store.Create(new EntityInstance
        {
            Id = "child-1",
            ParentId = "root-1",
            EntityType = "alpha",
            DefinitionId = "d",
            DefinitionVersion = 1,
            State = "building",
            Status = EntityStatus.InProgress,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = Base.AddMinutes(2),
        });
        store.Create(new EntityInstance
        {
            Id = "child-2",
            ParentId = "root-1",
            EntityType = "beta",
            DefinitionId = "d",
            DefinitionVersion = 1,
            State = "done",
            Status = EntityStatus.Completed,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = Base.AddMinutes(3),
        });

        var roots = await query.Query(
            new EntityQuery(null, null, null, EntitySort.Id, SortOrder.Asc, null, 50, RootOnly: true),
            CancellationToken.None);
        roots.Items.Select(e => e.Id).Should().Equal("root-1");

        var children = await query.Query(
            new EntityQuery(null, null, null, EntitySort.Id, SortOrder.Asc, null, 50, ParentId: "root-1"),
            CancellationToken.None);
        children.Items.Select(e => e.Id).Should().Equal("child-1", "child-2");

        var summary = await query.SummarizeChildren("root-1", CancellationToken.None);
        summary.Total.Should().Be(2);
        summary.Active.Should().Be(1);
        summary.ByType["alpha"].ByState["building"].Should().Be(1);
        summary.ByType["beta"].ByStatus["completed"].Should().Be(1);

        var parents = await query.ListParentIds(CancellationToken.None);
        parents.Should().Equal("root-1");
    }
}
