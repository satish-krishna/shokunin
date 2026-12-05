using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Contract.Tests;

/// <summary>
/// The behavior every IEntityQuery implementation must satisfy, run against real backends
/// (ADR-0021's "one shared store contract test"). Mirrors InMemoryEntityQueryTests so all three
/// adapters are held to one contract.
/// </summary>
public abstract class EntityQueryContractTests
{
    protected abstract (IEntityStore Store, IEntityQuery Query) NewPair();

    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static void Seed(
        IEntityStore store,
        params (string Id, string Type, string State, EntityStatus Status, int MinutesOld)[] rows)
    {
        foreach (var r in rows)
        {
            store.Create(new EntityInstance
            {
                Id = r.Id,
                EntityType = r.Type,
                DefinitionId = "d",
                DefinitionVersion = 1,
                State = r.State,
                Status = r.Status,
                Data = new JsonObject(),
                Seq = 0,
                CreatedUtc = Base.AddMinutes(r.MinutesOld)
            });
        }
    }

    private static EntityQuery Q(
        string? type = null,
        string? state = null,
        EntityStatus? status = null,
        EntitySort sort = EntitySort.CreatedUtc,
        SortOrder order = SortOrder.Desc,
        EntityKey? after = null,
        int limit = 50) => new(type, state, status, sort, order, after, limit);

    private static async Task<List<string>> WalkAll(IEntityQuery q, int pageSize, EntityQuery template)
    {
        var walked = new List<string>();
        EntityKey? after = null;
        do
        {
            var page = await q.Query(template with { After = after, Limit = pageSize }, CancellationToken.None);
            walked.AddRange(page.Items.Select(e => e.Id));
            after = page.Next;
        }
        while (after is not null);

        return walked;
    }

    [Fact]
    public async Task Newest_first_is_the_default_order()
    {
        var (store, q) = NewPair();
        Seed(store,
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("b", "t", "s", EntityStatus.InProgress, 3),
            ("c", "t", "s", EntityStatus.InProgress, 2));

        var page = await q.Query(Q(), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("b", "c", "a");
    }

    [Fact]
    public async Task Filters_are_exact_match_and_compose()
    {
        var (store, q) = NewPair();
        Seed(store,
            ("a", "kata", "plan", EntityStatus.InProgress, 1),
            ("b", "kata", "done", EntityStatus.Completed, 2),
            ("c", "triage", "plan", EntityStatus.InProgress, 3));

        (await q.Query(Q(type: "kata"), CancellationToken.None))
            .Items.Select(e => e.Id).Should().BeEquivalentTo(new[] { "a", "b" });
        (await q.Query(Q(type: "kata", state: "plan"), CancellationToken.None))
            .Items.Select(e => e.Id).Should().Equal("a");
        (await q.Query(Q(status: EntityStatus.Completed), CancellationToken.None))
            .Items.Select(e => e.Id).Should().Equal("b");
    }

    /// <summary>
    /// Every arm of the (Sort, Order) product gets its own walk. Before this theory existed, every
    /// walking fact in this suite used only the default (CreatedUtc, Desc) arm, so flipping Gt to Lt in
    /// the (Id, Desc) arm left the suite green while `?sort=id&amp;order=desc` paged forever.
    /// </summary>
    [Theory]
    [InlineData(EntitySort.CreatedUtc, SortOrder.Desc)]
    [InlineData(EntitySort.CreatedUtc, SortOrder.Asc)]
    [InlineData(EntitySort.Id, SortOrder.Asc)]
    [InlineData(EntitySort.Id, SortOrder.Desc)]
    public async Task A_full_keyset_walk_equals_an_unpaged_read(EntitySort sort, SortOrder order)
    {
        var (store, q) = NewPair();
        Seed(store, Enumerable.Range(0, 7)
            .Select(i => ($"e{i}", "t", "s", EntityStatus.InProgress, i))
            .ToArray());

        var unpaged = await q.Query(Q(sort: sort, order: order, limit: 50), CancellationToken.None);
        var walked = await WalkAll(q, 3, Q(sort: sort, order: order));

        walked.Should().Equal(unpaged.Items.Select(e => e.Id));
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Ties_on_the_sort_field_do_not_break_the_walk()
    {
        var (store, q) = NewPair();
        Seed(store,
            ("a", "t", "s", EntityStatus.InProgress, 5),
            ("b", "t", "s", EntityStatus.InProgress, 5),
            ("c", "t", "s", EntityStatus.InProgress, 5),
            ("d", "t", "s", EntityStatus.InProgress, 5),
            ("e", "t", "s", EntityStatus.InProgress, 5));

        var walked = await WalkAll(q, 2, Q());

        walked.Should().HaveCount(5);
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Id_ordering_is_byte_order_not_locale_order()
    {
        // Under COLLATE "C" every uppercase letter (0x41-0x5A) sorts below every lowercase letter
        // (0x61-0x7A), so "B" precedes "a". Under a locale collation such as en_US.utf8, primary-level
        // letter ordering puts "a" first instead. .NET StringComparer.Ordinal and MongoDB's binary
        // string ordering both agree with C, so this one expectation holds for all three adapters.
        //
        // These specific strings are load-bearing and must not be "tidied" into friendlier ids. An
        // earlier version of this fact used "A-b"/"A_b"/"Ab", which sort IDENTICALLY under both
        // collations because glibc ignores punctuation at the primary level -- it passed with the
        // collation removed, proving nothing. Changing these strings without re-running the mutation
        // check below silently restores that fake green.
        var (store, q) = NewPair();
        Seed(store,
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("B", "t", "s", EntityStatus.InProgress, 2),
            ("b", "t", "s", EntityStatus.InProgress, 3));

        var page = await q.Query(Q(sort: EntitySort.Id, order: SortOrder.Asc), CancellationToken.None);

        page.Items.Select(e => e.Id).Should().Equal("B", "a", "b");
    }

    [Fact]
    public async Task Next_is_null_on_the_final_page()
    {
        var (store, q) = NewPair();
        Seed(store, ("a", "t", "s", EntityStatus.InProgress, 1));

        var page = await q.Query(Q(limit: 50), CancellationToken.None);

        page.Items.Should().HaveCount(1);
        page.Next.Should().BeNull();
    }

    [Fact]
    public async Task A_cursor_naming_an_absent_row_still_advances()
    {
        // `After` is the exclusive lower bound in the requested order, NOT a pointer to a row that
        // must still exist. Proven per-provider rather than assumed: a WHERE-clause implementation
        // gets this right by construction, and "right by construction" with no fact behind it is the
        // exact shape of claim ADR-0032 records as having been false for Mongo dispatch for its
        // entire life.
        var (store, q) = NewPair();
        Seed(store,
            ("a", "t", "s", EntityStatus.InProgress, 1),
            ("b", "t", "s", EntityStatus.InProgress, 2),
            ("c", "t", "s", EntityStatus.InProgress, 3));

        var absent = new EntityKey(Base.AddMinutes(2), "zzz-never-created");

        var page = await q.Query(Q(after: absent), CancellationToken.None);

        // Default order is CreatedUtc descending, so only the minute-1 entity is strictly after a
        // cursor sitting at minute 2.
        page.Items.Select(e => e.Id).Should().Equal("a");
    }

    [Fact]
    public async Task ParentId_and_RootOnly_filter_direct_children_and_roots()
    {
        var (store, q) = NewPair();
        SeedWithParent(store,
            ("root-a", null, "root", "idle", EntityStatus.WaitingOnHuman, 1),
            ("root-b", null, "root", "idle", EntityStatus.WaitingOnHuman, 2),
            ("child-a1", "root-a", "node", "active", EntityStatus.InProgress, 3),
            ("child-a2", "root-a", "node", "done", EntityStatus.Completed, 4),
            ("grandchild-1", "child-a1", "leaf", "active", EntityStatus.WaitingOnHuman, 5),
            ("child-b1", "root-b", "node", "active", EntityStatus.WaitingOnHuman, 6));

        var roots = await q.Query(
            new EntityQuery(null, null, null, EntitySort.Id, SortOrder.Asc, null, 50, RootOnly: true),
            CancellationToken.None);
        roots.Items.Select(e => e.Id).Should().Equal("root-a", "root-b");

        var directChildrenOfA = await q.Query(
            new EntityQuery(null, null, null, EntitySort.Id, SortOrder.Asc, null, 50, ParentId: "root-a"),
            CancellationToken.None);
        directChildrenOfA.Items.Select(e => e.Id).Should().Equal("child-a1", "child-a2");
        directChildrenOfA.Items.Should().OnlyContain(e => e.ParentId == "root-a");

        var composed = await q.Query(
            new EntityQuery("node", "done", EntityStatus.Completed, EntitySort.Id, SortOrder.Asc, null, 50, ParentId: "root-a"),
            CancellationToken.None);
        composed.Items.Select(e => e.Id).Should().Equal("child-a2");
    }

    [Fact]
    public async Task SummarizeChildren_aggregates_direct_children_and_reflects_transitions()
    {
        var (store, q) = NewPair();
        SeedWithParent(store,
            ("p1", null, "container", "idle", EntityStatus.WaitingOnHuman, 1),
            ("c1", "p1", "alpha", "building", EntityStatus.InProgress, 2),
            ("c2", "p1", "alpha", "done", EntityStatus.Completed, 3),
            ("c3", "p1", "beta", "open", EntityStatus.WaitingOnHuman, 4),
            ("gc1", "c1", "gamma", "open", EntityStatus.WaitingOnHuman, 5));

        var empty = await q.SummarizeChildren("no-children", CancellationToken.None);
        empty.Total.Should().Be(0);
        empty.Active.Should().Be(0);
        empty.ByStatus["inProgress"].Should().Be(0);
        empty.ByStatus["failed"].Should().Be(0);

        var summary = await q.SummarizeChildren("p1", CancellationToken.None);
        summary.Total.Should().Be(3); // direct children only -- gc1 is excluded
        summary.Active.Should().Be(2); // c1 (InProgress) + c3 (WaitingOnHuman)
        summary.ByState["building"].Should().Be(1);
        summary.ByState["done"].Should().Be(1);
        summary.ByState["open"].Should().Be(1);
        summary.ByStatus["inProgress"].Should().Be(1);
        summary.ByStatus["waitingOnHuman"].Should().Be(1);
        summary.ByStatus["completed"].Should().Be(1);
        summary.ByStatus["failed"].Should().Be(0);
        summary.ByType["alpha"].Total.Should().Be(2);
        summary.ByType["alpha"].Active.Should().Be(1);
        summary.ByType["beta"].Total.Should().Be(1);
        summary.ByType["beta"].Active.Should().Be(1);

        // Transition c1 to Completed and verify the rollup updates immediately.
        var c1 = store.Load("c1")!;
        c1.State = "done";
        c1.Status = EntityStatus.Completed;
        store.SaveWithLog(
            c1,
            new TransitionRecord(PseudoKey.New(), "c1", 0, "building", "finish", null, "done", null, DateTimeOffset.UnixEpoch));

        var after = await q.SummarizeChildren("p1", CancellationToken.None);
        after.Total.Should().Be(3);
        after.Active.Should().Be(1);
        after.ByState["done"].Should().Be(2);
        after.ByState.ContainsKey("building").Should().BeFalse();
        after.ByType["alpha"].Active.Should().Be(0);
    }

    [Fact]
    public async Task ListParentIds_returns_distinct_non_null_parents()
    {
        var (store, q) = NewPair();
        SeedWithParent(store,
            ("root-1", null, "container", "idle", EntityStatus.WaitingOnHuman, 1),
            ("c1", "root-1", "node", "open", EntityStatus.WaitingOnHuman, 2),
            ("c2", "root-1", "node", "open", EntityStatus.WaitingOnHuman, 3),
            ("gc1", "c1", "leaf", "open", EntityStatus.WaitingOnHuman, 4));

        var parents = await q.ListParentIds(CancellationToken.None);
        parents.Should().BeEquivalentTo(new[] { "root-1", "c1" });
    }

    private static void SeedWithParent(
        IEntityStore store,
        params (string Id, string? ParentId, string Type, string State, EntityStatus Status, int MinutesOld)[] rows)
    {
        foreach (var r in rows)
        {
            store.Create(new EntityInstance
            {
                Id = r.Id,
                ParentId = r.ParentId,
                EntityType = r.Type,
                DefinitionId = "d",
                DefinitionVersion = 1,
                State = r.State,
                Status = r.Status,
                Data = new JsonObject(),
                Seq = 0,
                CreatedUtc = Base.AddMinutes(r.MinutesOld)
            });
        }
    }
}
