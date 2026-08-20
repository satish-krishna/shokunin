using System;
using System.Threading;
using System.Threading.Tasks;
using EphemeralMongo;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Shokunin.Modules.Workflows;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Infrastructure;
using Xunit;

namespace Shokunin.IntegrationTests;

public class TriageDecisionStoreTests : IAsyncLifetime
{
    private IMongoRunner? _runner;
    private MongoTriageDecisionStore _store = null!;

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
        var options = Options.Create(new WorkflowsOptions
        {
            ConnectionString = _runner.ConnectionString,
            DatabaseName = "shokunin_triage_store_test",
        });
        _store = new MongoTriageDecisionStore(new MongoClient(_runner.ConnectionString), options);
    }

    public Task DisposeAsync()
    {
        _runner?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Save_and_read_back_a_triage_decision()
    {
        var decision = new TriageDecision
        {
            Id = Guid.NewGuid().ToString(),
            Severity = "high",
            RecommendedAction = "escalate",
            Decision = "would-escalate",
            CreatedUtc = DateTime.UtcNow
        };

        await _store.Save(decision, CancellationToken.None);
        var all = await _store.All(CancellationToken.None);

        all.Should().ContainSingle().Which.Decision.Should().Be("would-escalate");
    }
}
