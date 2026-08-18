using System;
using System.Threading;
using System.Threading.Tasks;
using EphemeralMongo;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Switchyard.Modules.Workflows;
using Switchyard.Modules.Workflows.Domain;
using Switchyard.Modules.Workflows.Infrastructure;
using Xunit;

namespace Switchyard.IntegrationTests;

public class ToyRecordStoreTests : IAsyncLifetime
{
    private IMongoRunner? _runner;
    private MongoToyRecordStore _store = null!;

    public async Task InitializeAsync()
    {
        _runner = await MongoRunner.RunAsync(new MongoRunnerOptions { UseSingleNodeReplicaSet = true });
        var options = Options.Create(new WorkflowsOptions
        {
            ConnectionString = _runner.ConnectionString,
            DatabaseName = "switchyard_store_test",
        });
        _store = new MongoToyRecordStore(new MongoClient(_runner.ConnectionString), options);
    }

    public Task DisposeAsync()
    {
        _runner?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Saved_record_is_readable_by_id()
    {
        var record = new ToyRecord { Id = Guid.NewGuid().ToString(), Payload = "hello", CreatedUtc = DateTime.UtcNow };

        await _store.Save(record, CancellationToken.None);
        var read = await _store.Get(record.Id, CancellationToken.None);

        read.Should().NotBeNull();
        read!.Payload.Should().Be("hello");
    }
}
