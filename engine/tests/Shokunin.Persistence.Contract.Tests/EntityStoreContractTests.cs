using System;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Contract.Tests;

/// <summary>
/// The behavior every <see cref="IEntityStore"/> implementation must satisfy (ADR-0018,
/// ADR-0021's "one shared store contract test"). Mirrors <c>InMemoryEntityStoreTests</c> (Plan 1)
/// as an abstract base so both the EF/Postgres and Mongo adapters (Task 4) run the identical
/// behavior assertions against real backends. The stale-seq test is the anti-fake-green gate: it
/// must prove the store's own explicit fence throws, not that the database happened to serialize
/// two writes.
/// </summary>
public abstract class EntityStoreContractTests
{
    protected abstract IEntityStore NewStore();

    [Fact]
    public void Load_returns_null_for_missing() => NewStore().Load("nope").Should().BeNull();

    [Fact]
    public void Create_then_load_round_trips_data()
    {
        var s = NewStore();
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "feature",
            DefinitionId = "test-def",
            DefinitionVersion = 1,
            State = "plan",
            Status = EntityStatus.InProgress,
            Data = new JObject { ["title"] = "x", ["n"] = 42 },
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        });
        var e = s.Load("e1")!;
        e.State.Should().Be("plan");
        e.Data["n"]!.Value<int>().Should().Be(42);
    }

    [Fact]
    public void Save_with_matching_seq_advances_the_fence()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", DefinitionId = "test-def", DefinitionVersion = 1, State = "a", Data = new JObject(), Seq = 0, CreatedUtc = DateTime.UtcNow });
        var e = s.Load("e1")!;
        e.State = "b";
        s.Save(e);
        s.Load("e1")!.Seq.Should().Be(1);
    }

    [Fact]
    public void Save_does_not_mutate_the_passed_entity()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", DefinitionId = "test-def", DefinitionVersion = 1, State = "a", Data = new JObject(), Seq = 0, CreatedUtc = DateTime.UtcNow });
        var e = s.Load("e1")!;
        e.State = "b";
        s.Save(e);
        e.Seq.Should().Be(0);              // the caller's copy is NOT advanced by Save
        s.Load("e1")!.Seq.Should().Be(1);  // the store advanced
    }

    [Fact]
    public void Save_with_stale_seq_throws_and_does_not_write()   // THE anti-fake-green gate
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", DefinitionId = "test-def", DefinitionVersion = 1, State = "a", Data = new JObject(), Seq = 0, CreatedUtc = DateTime.UtcNow });
        var first = s.Load("e1")!;
        var second = s.Load("e1")!;   // two readers at seq 0
        first.State = "b";
        s.Save(first);                // one wins, seq -> 1
        second.State = "c";
        var act = () => s.Save(second);  // stale seq 0
        act.Should().Throw<ConcurrencyException>();
        s.Load("e1")!.State.Should().Be("b");   // loser's write did not land
    }

    [Fact]
    public void SaveWithLog_writes_the_entity_and_appends_the_log_together()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", DefinitionId = "test-def", DefinitionVersion = 1, State = "a", Data = new JObject(), Seq = 0, CreatedUtc = DateTime.UtcNow });
        var e = s.Load("e1")!;
        e.State = "b";
        s.SaveWithLog(e, new TransitionRecord(PseudoKey.New(), "e1", 0, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));

        var stored = s.Load("e1")!;
        stored.State.Should().Be("b");
        stored.Seq.Should().Be(1);
        s.Log("e1").Should().ContainSingle(r => r.From == "a" && r.To == "b");
    }

    [Fact]
    public void SaveWithLog_with_stale_seq_throws_and_writes_neither_entity_nor_log()   // THE atomicity anti-fake-green gate
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", DefinitionId = "test-def", DefinitionVersion = 1, State = "a", Data = new JObject(), Seq = 0, CreatedUtc = DateTime.UtcNow });
        var first = s.Load("e1")!;
        var second = s.Load("e1")!;   // two readers at seq 0
        first.State = "b";
        s.Save(first);                // one wins (plain Save, no log entry), seq -> 1
        second.State = "c";
        var act = () => s.SaveWithLog(
            second, new TransitionRecord(PseudoKey.New(), "e1", 0, "a", "go", null, "c", null, DateTimeOffset.UnixEpoch));  // stale seq 0

        act.Should().Throw<ConcurrencyException>();
        s.Load("e1")!.State.Should().Be("b");   // loser's entity write did not land -- unchanged from the winner's Save
        s.Log("e1").Should().BeEmpty();          // loser's log entry did not land either -- ALL-OR-NOTHING
    }

    [Fact]
    public void Create_then_load_round_trips_the_definition_pin()
    {
        var s = NewStore();
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 3,
            State = "plan",
            Status = EntityStatus.WaitingOnHuman,
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        });

        var e = s.Load("e1")!;
        e.DefinitionId.Should().Be("feature-statechart");
        e.DefinitionVersion.Should().Be(3);
    }

    [Fact]
    public void Save_does_not_change_the_definition_pin()
    {
        var s = NewStore();
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 1,
            State = "plan",
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        });

        var e = s.Load("e1")!;
        e.State = "build";
        s.Save(e);

        var reloaded = s.Load("e1")!;
        reloaded.State.Should().Be("build");
        reloaded.DefinitionId.Should().Be("feature-statechart");
        reloaded.DefinitionVersion.Should().Be(1);
    }

    [Fact]
    public void Create_rejects_a_duplicate_id()
    {
        var s = NewStore();
        var first = new EntityInstance
        {
            Id = "dup",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 1,
            State = "plan",
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        };
        s.Create(first);

        var second = new EntityInstance
        {
            Id = "dup",
            EntityType = "feature",
            DefinitionId = "feature-statechart",
            DefinitionVersion = 1,
            State = "plan",
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        };

        var act = () => s.Create(second);
        act.Should().Throw<ConcurrencyException>();
    }

    [Fact]
    public void Log_appends_and_reads_back_in_order()
    {
        var s = NewStore();
        s.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 0, "a", "go", null, "b", "user:x", DateTimeOffset.UnixEpoch));
        s.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 1, "b", "go", null, "c", null, DateTimeOffset.UnixEpoch));
        s.Log("e1").Select(r => r.To).Should().ContainInOrder("b", "c");
    }

    /// <summary>
    /// Appends records whose INSERTION order differs from their <c>Seq</c> order, so a store that
    /// returns append order passes the test above and fails this one. That gap was real: the EF
    /// adapter ordered by a store-assigned auto-increment column while the Mongo adapter ordered by
    /// <c>Seq</c>, and no fact here inserted records where the two could disagree. Also asserts the
    /// domain-minted <see cref="PseudoKey"/> round-trips, which nothing else proves.
    /// </summary>
    [Fact]
    public void Log_returns_records_in_seq_order_not_insertion_order()
    {
        var s = NewStore();
        var second = PseudoKey.New();
        var zeroth = PseudoKey.New();
        var first = PseudoKey.New();

        s.AppendLog(new TransitionRecord(second, "e1", 2, "c", "go", null, "d", null, DateTimeOffset.UnixEpoch));
        s.AppendLog(new TransitionRecord(zeroth, "e1", 0, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));
        s.AppendLog(new TransitionRecord(first, "e1", 1, "b", "go", null, "c", null, DateTimeOffset.UnixEpoch));

        var log = s.Log("e1");
        log.Select(r => r.Seq).Should().ContainInOrder(0L, 1L, 2L);
        log.Select(r => r.Id).Should().ContainInOrder(zeroth, first, second);
    }

    [Fact]
    public void Create_then_load_round_trips_created_utc()
    {
        var s = NewStore();
        var created = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "f",
            DefinitionId = "test-def",
            DefinitionVersion = 1,
            State = "a",
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = created
        });

        // Round-tripped to the second. Providers differ in sub-microsecond precision (Postgres
        // timestamp is microsecond-resolution, BSON UTC datetime is millisecond-resolution), so an
        // exact-tick assertion would pass on one provider and fail on the other for a reason that
        // has nothing to do with the behavior under test.
        s.Load("e1")!.CreatedUtc.Should().BeCloseTo(created, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// ADR-0035's incomplete-transition mark: it round-trips, it clears only for the seq that set it,
    /// and clearing it does NOT advance the entity's own seq.
    /// </summary>
    /// <remarks>
    /// The non-advance is the fact worth the most here. Every other write path on this port advances
    /// seq, and clearing through one of those would make the entity look as though it transitioned
    /// again -- feeding a bogus seq to the epoch gate and gating out the escalation timer
    /// EnterStateStep arms with this very value. A provider that implemented the clear as a
    /// read-modify-Save would pass a "the mark is gone" assertion and fail this one.
    /// </remarks>
    [Fact]
    public void The_pending_enter_mark_round_trips_and_clears_conditionally_without_advancing_seq()
    {
        var s = NewStore();
        s.Create(new EntityInstance
        {
            Id = "e1",
            EntityType = "f",
            DefinitionId = "test-def",
            DefinitionVersion = 1,
            State = "a",
            Data = new JObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
            PendingEnterSeq = 7,
            PendingEnterSince = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
        });

        var stored = s.Load("e1")!;
        stored.PendingEnterSeq.Should().Be(7, "the mark must survive the round trip or it records nothing");
        stored.PendingEnterSince.Should().NotBeNull();

        // A clear naming a DIFFERENT transition must not touch this one's mark, which is what makes
        // the clear safe against a transition that overtook it.
        s.ClearPendingEnter("e1", 6);
        s.Load("e1")!.PendingEnterSeq.Should().Be(7, "a clear for another seq must be a no-op");

        var seqBefore = s.Load("e1")!.Seq;

        s.ClearPendingEnter("e1", 7);

        var after = s.Load("e1")!;
        after.PendingEnterSeq.Should().BeNull();
        after.PendingEnterSince.Should().BeNull("both members are set and cleared together, never independently");
        after.Seq.Should().Be(seqBefore, "clearing the mark must NOT advance seq -- see IEntityStore.ClearPendingEnter");

        // Safe to call twice: an operator retry, or a re-run of an idempotent EnterStateStep, must not
        // throw or mutate anything.
        s.ClearPendingEnter("e1", 7);
        s.Load("e1")!.Seq.Should().Be(seqBefore);
    }
}
