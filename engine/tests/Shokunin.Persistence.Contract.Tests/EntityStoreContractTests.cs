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
            State = "plan",
            Status = EntityStatus.InProgress,
            Data = new JObject { ["title"] = "x", ["n"] = 42 },
            Seq = 0
        });
        var e = s.Load("e1")!;
        e.State.Should().Be("plan");
        e.Data["n"]!.Value<int>().Should().Be(42);
    }

    [Fact]
    public void Save_with_matching_seq_advances_the_fence()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
        var e = s.Load("e1")!;
        e.State = "b";
        s.Save(e);
        s.Load("e1")!.Seq.Should().Be(1);
    }

    [Fact]
    public void Save_does_not_mutate_the_passed_entity()
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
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
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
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
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
        var e = s.Load("e1")!;
        e.State = "b";
        s.SaveWithLog(e, new TransitionRecord("e1", 0, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));

        var stored = s.Load("e1")!;
        stored.State.Should().Be("b");
        stored.Seq.Should().Be(1);
        s.Log("e1").Should().ContainSingle(r => r.From == "a" && r.To == "b");
    }

    [Fact]
    public void SaveWithLog_with_stale_seq_throws_and_writes_neither_entity_nor_log()   // THE atomicity anti-fake-green gate
    {
        var s = NewStore();
        s.Create(new EntityInstance { Id = "e1", EntityType = "f", State = "a", Data = new JObject(), Seq = 0 });
        var first = s.Load("e1")!;
        var second = s.Load("e1")!;   // two readers at seq 0
        first.State = "b";
        s.Save(first);                // one wins (plain Save, no log entry), seq -> 1
        second.State = "c";
        var act = () => s.SaveWithLog(
            second, new TransitionRecord("e1", 0, "a", "go", null, "c", null, DateTimeOffset.UnixEpoch));  // stale seq 0

        act.Should().Throw<ConcurrencyException>();
        s.Load("e1")!.State.Should().Be("b");   // loser's entity write did not land -- unchanged from the winner's Save
        s.Log("e1").Should().BeEmpty();          // loser's log entry did not land either -- ALL-OR-NOTHING
    }

    [Fact]
    public void Log_appends_and_reads_back_in_order()
    {
        var s = NewStore();
        s.AppendLog(new TransitionRecord("e1", 0, "a", "go", null, "b", "user:x", DateTimeOffset.UnixEpoch));
        s.AppendLog(new TransitionRecord("e1", 1, "b", "go", null, "c", null, DateTimeOffset.UnixEpoch));
        s.Log("e1").Select(r => r.To).Should().ContainInOrder("b", "c");
    }
}
