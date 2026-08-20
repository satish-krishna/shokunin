using System;
using System.Threading.Tasks;
using EphemeralMongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Stands up a real ephemeral single-node-replica-set mongod for the lifetime of the test class
/// that consumes it through <see cref="IClassFixture{TFixture}"/>. Deliberate duplicate of the
/// EphemeralMongo fixture pattern <see cref="SkeletonAppFactory"/> and
/// <c>Shokunin.Persistence.Mongo.Tests.MongoFixture</c> use -- per the persistence-provider-rework
/// Task 5 fixture ruling, a little duplication here is fine.
/// </summary>
public sealed class TriageMongoFixture : IAsyncLifetime
{
    private IMongoRunner? _runner;

    public string ConnectionString
    {
        get
        {
            if (_runner is null)
                throw new InvalidOperationException("TriageMongoFixture has not been initialized. Call InitializeAsync first.");
            return _runner.ConnectionString;
        }
    }

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
    }

    public Task DisposeAsync()
    {
        _runner?.Dispose();
        return Task.CompletedTask;
    }
}
