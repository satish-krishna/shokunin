using System;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Driver;
using Switchyard.Modules.Workflows.Domain;
using Xunit;

namespace Switchyard.IntegrationTests;

public class WalkingSkeletonTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();
    public async Task DisposeAsync() => await ((IAsyncLifetime)_factory).DisposeAsync();

    private sealed record StartResponse(string InstanceId);
    private sealed record StatusResponse(string InstanceId, string Status, string Data);

    [Fact]
    public async Task Toy_workflow_runs_end_to_end_and_writes_a_durable_record()
    {
        var client = _factory.CreateClient();

        // Start the toy workflow.
        var start = await client.PostAsync("/instances", content: null);
        start.EnsureSuccessStatusCode();
        var started = await start.Content.ReadFromJsonAsync<StartResponse>();
        started!.InstanceId.Should().NotBeNullOrEmpty();

        // Poll status until Complete (bounded, so a stall fails loud).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        StatusResponse? status = null;
        while (DateTime.UtcNow < deadline)
        {
            var resp = await client.GetAsync($"/instances/{started.InstanceId}");
            if (resp.IsSuccessStatusCode)
            {
                status = await resp.Content.ReadFromJsonAsync<StatusResponse>();
                if (status!.Status == "Complete") break;
            }
            await Task.Delay(200);
        }

        status.Should().NotBeNull();
        status!.Status.Should().Be("Complete");

        // The proof: the durable side effect landed in Mongo, read straight from the store.
        var collection = new MongoClient(_factory.ConnectionString)
            .GetDatabase(_factory.DatabaseName)
            .GetCollection<ToyRecord>("toy_records");
        var records = await (await collection.FindAsync(FilterDefinition<ToyRecord>.Empty)).ToListAsync();

        records.Should().ContainSingle();
        records[0].Payload.Should().Be(SkeletonAppFactory.StubApiBody);
    }
}
