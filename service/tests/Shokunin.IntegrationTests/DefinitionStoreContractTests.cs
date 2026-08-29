using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The behavior every IDefinitionStore implementation must satisfy (ADR-0021's "one shared store
/// contract test... run against real servers"). Each subclass supplies a store bound to its own real
/// backend; the facts below are identical for both, which is the whole point.
/// </summary>
/// <remarks>
/// <para>
/// NewStore() must return a store over a FRESH, EMPTY catalog on every call. NewStoreOnSameData() must
/// return an ADDITIONAL independent store over the SAME data as the most recent NewStore() call, and
/// must be callable repeatedly — the concurrency fact needs five independent connections/contexts
/// pointed at one catalog, because five operations on one EF context are not concurrent in any
/// meaningful sense.
/// </para>
/// <para>
/// Every store a subclass builds must be given Races.For&lt;T&gt;() as its logger. That is what turns
/// the concurrency fact from "these versions are consistent with a collision" into "a collision
/// happened, and the loser recovered".
/// </para>
/// </remarks>
public abstract class DefinitionStoreContractTests
{
    protected abstract IDefinitionStore NewStore();

    protected abstract IDefinitionStore NewStoreOnSameData();

    /// <summary>The collision counter every store built by a subclass must log into. See the remarks
    /// on this class.</summary>
    protected DefinitionStoreRaceLog Races { get; } = new();

    private const string TextA = "{\"entityType\":\"ticket\",\"initial\":\"open\"}";
    private const string TextB = "{\"entityType\":\"ticket\",\"initial\":\"triage\"}";

    private static DefinitionDraft Draft(string id, string text, DefinitionKind kind = DefinitionKind.Statechart) =>
        new(id, kind, text, "user:pm");

    /// <summary>Distinct content per racer, so no racer's publish can short-circuit on another's.</summary>
    private static string RacerText(int racer) => $"{{\"entityType\":\"ticket\",\"initial\":\"s{racer}\"}}";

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
        (await store.List(Query(), CancellationToken.None)).Items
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

    /// <summary>
    /// The reason the uniqueness constraint exists, and the one fact that proves the recompute-and-retry
    /// loop rather than assuming it. Every racer computes the same next version from the same read; the
    /// WRITE decides who gets it, and the losers recompute. A check-then-act pre-read would let two of
    /// them write the same version.
    /// </summary>
    /// <remarks>
    /// Five racers rather than two, and a collision asserted rather than hoped for. Two publishes
    /// landing on {1, 2} is satisfied equally well by two writes that merely serialized and never
    /// collided, so the old two-publisher fact could not tell the retry loop working apart from the
    /// retry loop never running — a missing Detach in PgDefinitionStore would have surfaced only as an
    /// occasional flake. Five racers against one row force genuine collisions on essentially every run,
    /// and Races counts them, so a round in which nothing collided is retried rather than counted as
    /// proof. The two-publisher fact is gone rather than kept beside this one: it asserts a strictly
    /// weaker form of the same property and would only cost wall-clock time on the suite's slowest path.
    /// </remarks>
    [Fact]
    public async Task Concurrent_publishes_of_different_content_collide_and_are_arbitrated_into_a_gapless_run()
    {
        const int racers = 5;
        const int rounds = 5;

        for (var round = 1; round <= rounds; round++)
        {
            Races.Reset();

            var stores = new IDefinitionStore[racers];
            stores[0] = NewStore();
            for (var i = 1; i < racers; i++)
            {
                stores[i] = NewStoreOnSameData();
            }

            // Started in a tight loop and awaited together: each Publish runs synchronously only as far
            // as its first read, so all five reads are in flight before any of them writes.
            var publishes = new Task<Result<PublishOutcome>>[racers];
            for (var i = 0; i < racers; i++)
            {
                publishes[i] = stores[i].Publish(Draft("ticket", RacerText(i)), CancellationToken.None);
            }

            var results = await Task.WhenAll(publishes);

            results.Should().OnlyContain(
                r => r.IsSuccess,
                "losing a version race is ordinary contention the retry budget must absorb, not a Conflict");
            results.Select(r => r.Value!.Record.Version).Should().BeEquivalentTo(
                Enumerable.Range(1, racers),
                "every racer must end up on its own version, with no duplicates and no gaps");

            if (Races.Collisions > 0)
            {
                return;
            }
        }

        Assert.Fail(
            $"{rounds} rounds of {racers} concurrent publishes produced no version collision at all, so " +
            "nothing here exercised the recompute-and-retry path this fact exists to prove.");
    }

    [Fact]
    public async Task Republishing_identical_content_over_a_deprecated_latest_mints_a_new_active_version()
    {
        // The idempotency short-circuit compares content against the latest version; if it ignores that
        // version's status, deprecating the only version of a definition traps it: the republish matches
        // the deprecated head, writes nothing, and the id stays unreadable and unlisted forever, with
        // "change your bytes" as the only way out.
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Deprecate("ticket", 1, CancellationToken.None);

        var republished = await store.Publish(Draft("ticket", TextA), CancellationToken.None);

        republished.Value!.Created.Should().BeTrue("a deprecated head is not something to be idempotent against");
        republished.Value.Record.Version.Should().Be(2);
        republished.Value.Record.Status.Should().Be(DefinitionStatus.Active);

        (await store.Latest("ticket", CancellationToken.None)).Value!.Version.Should()
            .Be(2, "the definition is readable again");
        (await store.List(Query(), CancellationToken.None)).Items
            .Should().ContainSingle().Which.Version.Should().Be(2);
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

        (await store.List(Query(), CancellationToken.None)).Items
            .Should().BeEmpty();
        (await store.List(Query(includeDeprecated: true), CancellationToken.None)).Items
            .Should().ContainSingle().Which.Status.Should().Be(DefinitionStatus.Deprecated);
    }

    [Fact]
    public async Task List_returns_the_latest_ACTIVE_version_when_a_newer_version_is_deprecated()
    {
        // This fact exists to pin WHERE the filter runs, which is invisible in the result of every
        // other listing fact. Filters must apply INSIDE the grouped "latest version per id"
        // subquery. Applied after the grouping instead, this query finds version 2, discovers it is
        // deprecated, discards it, and returns nothing -- silently dropping an id whose active
        // version an entity may still be pinned to. Both placements produce identical results for
        // every single-version id, which is why the rest of the suite cannot tell them apart.
        var store = NewStore();
        await store.Publish(Draft("two-version-def", TextA), CancellationToken.None);
        await store.Publish(Draft("two-version-def", TextB), CancellationToken.None);
        await store.Deprecate("two-version-def", 2, CancellationToken.None);

        var summaries = (await store.List(Query(), CancellationToken.None)).Items;

        summaries.Should().ContainSingle(s => s.Id == "two-version-def")
            .Which.Version.Should().Be(1);
    }

    [Fact]
    public async Task List_returns_one_row_per_id_at_its_latest_version()
    {
        var store = NewStore();
        await store.Publish(Draft("ticket", TextA), CancellationToken.None);
        await store.Publish(Draft("ticket", TextB), CancellationToken.None);
        await store.Publish(Draft("incident", TextA), CancellationToken.None);

        var listed = (await store.List(Query(), CancellationToken.None)).Items;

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

        var listed = (await store.List(Query(kind: DefinitionKind.Workflow), CancellationToken.None)).Items;

        listed.Should().ContainSingle().Which.Id.Should().Be("some-workflow");
    }

    /// <summary>
    /// Every arm of the (Sort, Order) product gets its own walk. Before this theory existed, every
    /// walking fact in this suite used only the default (CreatedUtc, Desc) arm, so flipping Gt to Lt in
    /// the (Id, Desc) arm left the suite green while `?sort=id&amp;order=desc` paged forever.
    /// </summary>
    [Theory]
    [InlineData(DefinitionSort.CreatedUtc, SortOrder.Desc)]
    [InlineData(DefinitionSort.CreatedUtc, SortOrder.Asc)]
    [InlineData(DefinitionSort.Id, SortOrder.Asc)]
    [InlineData(DefinitionSort.Id, SortOrder.Desc)]
    public async Task A_full_keyset_walk_equals_an_unpaged_read(DefinitionSort sort, SortOrder order)
    {
        var store = NewStore();
        foreach (var id in new[] { "a", "b", "c", "d", "e", "f", "g" })
            await Publish(store, id);

        var unpaged = await store.List(Query(sort: sort, order: order, limit: 50), CancellationToken.None);

        var walked = new List<string>();
        DefinitionKey? after = null;
        do
        {
            var page = await store.List(
                Query(sort: sort, order: order, after: after, limit: 3), CancellationToken.None);
            walked.AddRange(page.Items.Select(s => s.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().Equal(unpaged.Items.Select(s => s.Id));
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task The_name_filter_matches_a_substring_case_insensitively()
    {
        var store = NewStore();
        await Publish(store, "kata-launch");
        await Publish(store, "TRIAGE-KATA");
        await Publish(store, "unrelated");

        var page = await store.List(Query(name: "kata"), CancellationToken.None);

        page.Items.Select(s => s.Id).Should().BeEquivalentTo(new[] { "kata-launch", "TRIAGE-KATA" });
    }

    [Fact]
    public async Task A_wildcard_in_the_name_filter_is_matched_literally()
    {
        // Unescaped, a '%' turns a Postgres LIKE into match-anything and quietly returns the whole
        // catalog. This fact goes red the moment the escaping is dropped.
        var store = NewStore();
        await Publish(store, "alpha");
        await Publish(store, "beta");

        var page = await store.List(Query(name: "%"), CancellationToken.None);

        page.Items.Should().BeEmpty();
    }

    /// <summary>
    /// The definitions equivalent of EntityQueryContractTests.Ties_on_the_sort_field_do_not_break_the_walk
    /// -- "the fact that actually proves the composite cursor" per the design spec, since a single-field
    /// cursor passes a full-walk fact but fails one where several rows share the sort field's value.
    /// </summary>
    /// <remarks>
    /// Unlike EntityQueryContractTests.Seed, IDefinitionStore.Publish stamps CreatedUtc itself
    /// (DateTime.UtcNow at each store implementation) with no injected clock and no parameter to
    /// override it, so a tie cannot be FORCED deterministically through the public port the way the
    /// entities fact forces one. The strongest fact reachable here publishes many distinct ids
    /// CONCURRENTLY, on independent store instances over the same data, which maximizes the chance real
    /// writes land on the same tick and is certain to collide within the same millisecond on Mongo,
    /// where CreatedUtc is BSON-truncated. The walk must visit every id exactly once regardless of
    /// whether a genuine tie materializes on a given run and a given provider.
    /// </remarks>
    [Fact]
    public async Task Definitions_sharing_one_CreatedUtc_do_not_break_the_walk()
    {
        const int count = 8;

        var stores = new IDefinitionStore[count];
        stores[0] = NewStore();
        for (var i = 1; i < count; i++)
        {
            stores[i] = NewStoreOnSameData();
        }

        var publishes = new Task<Result<PublishOutcome>>[count];
        for (var i = 0; i < count; i++)
        {
            publishes[i] = stores[i].Publish(Draft($"tie-{i}", TextA), CancellationToken.None);
        }

        await Task.WhenAll(publishes);

        var reader = NewStoreOnSameData();
        var walked = new List<string>();
        DefinitionKey? after = null;
        do
        {
            var page = await reader.List(Query(after: after, limit: 3), CancellationToken.None);
            walked.AddRange(page.Items.Select(s => s.Id));
            after = page.Next;
        }
        while (after is not null);

        walked.Should().HaveCount(count);
        walked.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Next_is_null_on_the_final_page()
    {
        var store = NewStore();
        await Publish(store, "solo");

        var page = await store.List(Query(limit: 50), CancellationToken.None);

        page.Items.Should().HaveCount(1);
        page.Next.Should().BeNull();
    }

    /// <summary>
    /// The definitions equivalent of EntityQueryContractTests.A_cursor_naming_an_absent_row_still_advances.
    /// After is the exclusive lower bound in the requested order, NOT a pointer to a row that must still
    /// exist. Publish stamps its own CreatedUtc, so the absent key's timestamp is read back from an
    /// actually-published row rather than constructed, and paired with an id that sorts after every real
    /// id so it matches no row by coincidence.
    /// </summary>
    // Quarantined by GitHub issue #44: intermittently returns an empty page where one row is
    // expected, seen once in three CI runs on the Mongo derivation, failing in 30ms -- an assertion
    // rather than a deadline. The blocking CI job excludes this trait and the non-blocking
    // flaky-quarantine job runs it, so the sample keeps growing without a known intermittent gating
    // unrelated work. Delete this trait when #44 closes.
    //
    // The trait sits on the SHARED base method, so it quarantines the Postgres derivation too. That
    // coverage cost is deliberate; the trait cannot target one derivation without restructuring the
    // contract-test shape.
    //
    // Worth ruling out before anything else: this walks a keyset cursor whose tiebreak is `id`, and
    // an empty page where a row was expected is the shape a provider sort disagreement produces.
    // See CLAUDE.md on why definitions.id is declared COLLATE "C".
    [Fact]
    [Trait("Stability", "Flaky")]
    public async Task A_cursor_naming_an_absent_row_still_advances()
    {
        var store = NewStore();
        await Publish(store, "a");
        await Publish(store, "b");
        await Publish(store, "c");

        var unpaged = (await store.List(Query(limit: 50), CancellationToken.None)).Items;
        // Default order is CreatedUtc descending, so index 1 is the middle-published row.
        var middle = unpaged[1];
        var absent = new DefinitionKey(middle.CreatedUtc, "zzz-never-published");

        var page = await store.List(Query(after: absent), CancellationToken.None);

        page.Items.Select(s => s.Id).Should().Equal(unpaged[2].Id);
    }

    [Fact]
    public async Task Id_sort_is_byte_order_on_every_provider()
    {
        // Under COLLATE "C" every uppercase letter (0x41-0x5A) sorts below every lowercase letter
        // (0x61-0x7A), so "B" precedes "a". Under a locale collation such as en_US.utf8, primary-level
        // letter ordering puts "a" first. Mongo's binary ordering and .NET StringComparer.Ordinal both
        // agree with C, so one expectation holds for every provider.
        //
        // These strings are load-bearing and must not be "tidied" into friendlier ids. An earlier
        // version of the equivalent entities fact used "A-b"/"A_b"/"Ab", which sort identically under
        // both collations -- it passed with the collation removed and proved nothing.
        var store = NewStore();
        await Publish(store, "a");
        await Publish(store, "B");
        await Publish(store, "b");

        var page = await store.List(
            Query(sort: DefinitionSort.Id, order: SortOrder.Asc), CancellationToken.None);

        page.Items.Select(s => s.Id).Should().Equal("B", "a", "b");
    }

    private static DefinitionQuery Query(
        DefinitionKind? kind = null,
        bool includeDeprecated = false,
        string? name = null,
        DefinitionSort sort = DefinitionSort.CreatedUtc,
        SortOrder order = SortOrder.Desc,
        DefinitionKey? after = null,
        int limit = 50) => new(kind, includeDeprecated, name, sort, order, after, limit);

    private static Task<Result<PublishOutcome>> Publish(IDefinitionStore store, string id) =>
        store.Publish(Draft(id, TextA), CancellationToken.None);
}
