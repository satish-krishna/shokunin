using System;
using System.Threading.Tasks;
using Xunit;

namespace Switchyard.Workflows.SerializationTests;

/// <summary>
/// Deliberate duplicate of <c>Switchyard.Workflows.Tests.MongoFixture</c> (itself ported from
/// <c>D:\Repos\workflow-binding-spike\src\WorkflowBinding.Spike.Tests\MongoFixture.cs</c>).
///
/// <para>
/// This project is a SEPARATE test assembly from <c>Switchyard.Workflows.Tests</c> on purpose -- see
/// <see cref="ScopedSerializationTests"/>'s remarks for why. <c>BsonClassMap</c> freezing and
/// <c>ScopedWorkflowDataSerialization</c>'s amend-in-place of <c>WorkflowInstance</c>'s Data member
/// map are both permanent, process-global, one-way operations for the life of the process, so this
/// test class must not share a process (and therefore not share a test assembly, since
/// <c>dotnet test</c> runs each test assembly in its own VSTest host process) with any test that
/// exercises the STOCK, zero-custom-registration Mongo persistence path. This class has zero
/// BSON-registration side effects of its own, so duplicating it here (rather than referencing
/// <c>Switchyard.Workflows.Tests</c>) keeps this project self-contained, exactly as the reference spike did.
/// </para>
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

    public string DatabaseName => "switchyard_serialization";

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
