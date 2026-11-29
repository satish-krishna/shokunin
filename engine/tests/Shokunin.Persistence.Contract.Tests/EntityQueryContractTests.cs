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
}
