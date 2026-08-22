using System;
using System.Threading.Tasks;
using Xunit;

namespace Shokunin.Locking.Mongo.Tests;

/// <summary>
/// Deliberate duplicate of <c>Shokunin.Persistence.Mongo.Tests.MongoFixture</c> (itself a deliberate
/// duplicate of the engine's other Mongo fixtures) -- see that class's remarks for why: `dotnet test`
/// runs each test assembly in its own VSTest host process, so duplicating this small fixture here
/// keeps this project self-contained rather than pulling in an unrelated test assembly as a
/// dependency.
/// </summary>
public sealed class MongoFixture : IAsyncLifetime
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
