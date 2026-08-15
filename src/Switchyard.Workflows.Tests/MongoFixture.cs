using System;
using System.Threading.Tasks;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Ported from <c>D:\Repos\workflow-binding-spike\src\WorkflowBinding.Spike.Tests\MongoFixture.cs</c>.
/// Stands up a single-node replica-set EphemeralMongo instance for the lifetime of the test class
/// (or collection) that consumes it via <see cref="IClassFixture{TFixture}"/> /
/// <see cref="ICollectionFixture{TFixture}"/>. A replica set (not a standalone mongod) is required
/// because WorkflowCore.Persistence.MongoDB relies on transactions, which MongoDB only supports
/// against a replica set.
/// </summary>
public class MongoFixture : IAsyncLifetime
{
    private EphemeralMongo.IMongoRunner? _runner;
    private string? _connectionString;

    public string ConnectionString
    {
        get
        {
            if (_connectionString == null)
                throw new InvalidOperationException("MongoFixture has not been initialized. Call InitializeAsync first.");
            return _connectionString;
        }
    }

    public string DatabaseName => "switchyard";

    public async Task InitializeAsync()
    {
        var options = new EphemeralMongo.MongoRunnerOptions
        {
            UseSingleNodeReplicaSet = true
        };

        _runner = await EphemeralMongo.MongoRunner.RunAsync(options);
        _connectionString = _runner.ConnectionString;
    }

    public Task DisposeAsync()
    {
        if (_runner != null)
        {
            _runner.Dispose();
        }
        return Task.CompletedTask;
    }
}
