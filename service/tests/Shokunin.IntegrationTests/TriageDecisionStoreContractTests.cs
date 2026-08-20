using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Workflows.Domain;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The behavior every <see cref="ITriageDecisionStore"/> implementation must satisfy (ADR-0021's
/// "one shared store contract test"). Mirrors the round-trip the (now superseded, deleted)
/// <c>TriageDecisionStoreTests</c> asserted, plus an explicit ordering fact: per the swapping-
/// providers findings, the STORE owns "in order" -- <see cref="All"/> must not depend on whatever
/// order the backend happens to return rows/documents in, so both the Postgres and Mongo
/// subclasses run this identical suite against real backends.
/// </summary>
public abstract class TriageDecisionStoreContractTests
{
    protected abstract ITriageDecisionStore NewStore();

    [Fact]
    public async Task Save_then_read_back_via_All_returns_the_decision()
    {
        var store = NewStore();
        var decision = new TriageDecision
        {
            Id = Guid.NewGuid().ToString(),
            Severity = "high",
            RecommendedAction = "escalate",
            Decision = "would-escalate",
            CreatedUtc = DateTime.UtcNow,
        };

        await store.Save(decision, CancellationToken.None);
        var all = await store.All(CancellationToken.None);

        all.Should().ContainSingle().Which.Decision.Should().Be("would-escalate");
    }

    [Fact]
    public async Task All_returns_decisions_ordered_by_CreatedUtc_not_insertion_order()
    {
        var store = NewStore();
        var baseline = DateTime.UtcNow;

        var first = NewDecision("first", baseline);
        var second = NewDecision("second", baseline.AddSeconds(1));
        var third = NewDecision("third", baseline.AddSeconds(2));

        // Saved out of chronological order on purpose -- if All() merely reflected the backend's
        // natural/insertion return order, this would come back "second, third, first" instead of
        // CreatedUtc order. Proves the store's own explicit sort, not incidental DB behavior.
        await store.Save(second, CancellationToken.None);
        await store.Save(third, CancellationToken.None);
        await store.Save(first, CancellationToken.None);

        var all = await store.All(CancellationToken.None);

        all.Select(d => d.Decision).Should().ContainInOrder("first", "second", "third");
    }

    private static TriageDecision NewDecision(string decisionLabel, DateTime createdUtc) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Severity = "high",
        RecommendedAction = "escalate",
        Decision = decisionLabel,
        CreatedUtc = createdUtc,
    };
}
