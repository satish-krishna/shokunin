using System;
using System.Linq;
using FluentAssertions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Statecharts.Tests;

public class InMemoryEntityStoreTests
{
    private static EntityInstance New(string id) => new()
    {
        Id = id, EntityType = "sample", DefinitionId = "test-def", DefinitionVersion = 1,
        State = "a", Status = EntityStatus.InProgress, Data = new JsonObject(), Seq = 0,
        CreatedUtc = DateTime.UtcNow
    };

    [Fact]
    public void Create_then_load_returns_the_entity()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        store.Load("e1")!.State.Should().Be("a");
    }

    [Fact]
    public void Save_with_matching_seq_persists_and_advances_seq()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var e = store.Load("e1")!;
        e.State = "b"; store.Save(e);
        store.Load("e1")!.State.Should().Be("b");
        store.Load("e1")!.Seq.Should().Be(1);
    }

    [Fact]
    public void Save_does_not_mutate_the_passed_entity()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var e = store.Load("e1")!;
        e.State = "b";
        store.Save(e);
        e.Seq.Should().Be(0);                     // the caller's copy is NOT advanced by Save
        store.Load("e1")!.Seq.Should().Be(1);      // the store advanced
    }

    [Fact]
    public void Save_with_stale_seq_throws()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var stale = store.Load("e1")!;
        var fresh = store.Load("e1")!;
        fresh.State = "b"; store.Save(fresh);           // advances stored seq to 1
        stale.State = "c";
        var act = () => store.Save(stale);              // stale.Seq == 0
        act.Should().Throw<ConcurrencyException>();
    }

    [Fact]
    public void SaveWithLog_writes_the_entity_and_appends_the_log_together()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var e = store.Load("e1")!;
        e.State = "b";
        store.SaveWithLog(e, new TransitionRecord(PseudoKey.New(), "e1", 0, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));

        store.Load("e1")!.State.Should().Be("b");
        store.Load("e1")!.Seq.Should().Be(1);
        store.Log("e1").Should().ContainSingle(r => r.From == "a" && r.To == "b");
    }

    [Fact]
    public void SaveWithLog_with_stale_seq_throws_and_writes_neither_entity_nor_log()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var stale = store.Load("e1")!;
        var fresh = store.Load("e1")!;
        fresh.State = "b"; store.Save(fresh);           // advances stored seq to 1, no log entry
        stale.State = "c";
        var act = () => store.SaveWithLog(
            stale, new TransitionRecord(PseudoKey.New(), "e1", 0, "a", "go", null, "c", null, DateTimeOffset.UnixEpoch));  // stale.Seq == 0

        act.Should().Throw<ConcurrencyException>();
        store.Load("e1")!.State.Should().Be("b");   // unchanged from the winner's Save
        store.Log("e1").Should().BeEmpty();          // no log entry from the loser -- all-or-nothing
    }

    [Fact]
    public void Log_returns_appended_records_in_order()
    {
        var store = new InMemoryEntityStore();
        store.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 1, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));
        store.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 2, "b", "next", null, "c", null, DateTimeOffset.UnixEpoch));
        store.Log("e1").Select(r => r.To).Should().ContainInOrder("b", "c");
    }

    /// <summary>Mirrors the shared <c>EntityStoreContractTests</c> fact of the same shape: this
    /// double must order the log by Seq like the real stores, or a Seq-ordering defect passes here
    /// and fails against Postgres and Mongo.</summary>
    [Fact]
    public void Log_returns_records_in_seq_order_not_insertion_order()
    {
        var store = new InMemoryEntityStore();
        store.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 2, "c", "go", null, "d", null, DateTimeOffset.UnixEpoch));
        store.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 0, "a", "go", null, "b", null, DateTimeOffset.UnixEpoch));
        store.AppendLog(new TransitionRecord(PseudoKey.New(), "e1", 1, "b", "go", null, "c", null, DateTimeOffset.UnixEpoch));

        store.Log("e1").Select(r => r.Seq).Should().ContainInOrder(0L, 1L, 2L);
    }

    [Fact]
    public void Data_is_cloned_so_external_mutation_cannot_reach_the_store()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));

        // After Load, mutating the returned instance's Data must NOT change stored state
        var e = store.Load("e1")!;
        e.Data["x"] = 1;
        store.Load("e1")!.Data.Should().NotContainKey("x");

        // After Save, mutating the passed instance's Data must NOT change stored state
        var e2 = store.Load("e1")!;
        e2.Data["y"] = 2;
        store.Save(e2);
        e2.Data["y"] = 999;  // mutate after save
        store.Load("e1")!.Data["y"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public void Create_with_duplicate_id_throws()
    {
        var store = new InMemoryEntityStore();
        store.Create(New("e1"));
        var act = () => store.Create(New("e1"));
        act.Should().Throw<ConcurrencyException>();
    }
}
