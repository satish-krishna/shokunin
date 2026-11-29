using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shokunin.Persistence.Mongo;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.SerializationTests;

public class ScopedWriteNestedValueStep : StepBody
{
    public override ExecutionResult Run(IStepExecutionContext context)
    {
        var data = (JsonObject)context.Workflow.Data;
        data["order"] = new JsonObject { ["total"] = 42 };
        return ExecutionResult.Next();
    }
}

public class ScopedJsonObjectDataWorkflow : IWorkflow
{
    public const string WorkflowId = "scoped-jsonobject-data-workflow";

    public string Id => WorkflowId;
    public int Version => 1;

    public void Build(IWorkflowBuilder<object> builder)
    {
        builder.StartWith<ScopedWriteNestedValueStep>();
    }
}

public class OtherDoc
{
    public ObjectId Id { get; set; }

    public object? Payload { get; set; }
}

public class ScopedSerializationTests : IClassFixture<MongoFixture>, IAsyncLifetime
{
    private readonly MongoFixture _fixture;
    private IWorkflowHost? _host;

    public ScopedSerializationTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _host?.Stop();
        return Task.CompletedTask;
    }

    private (IWorkflowHost host, IPersistenceProvider persistence) BuildHost(
        string databaseName, Action<IWorkflowHost> registerWorkflow)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UseMongoDB(_fixture.ConnectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });

        var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IWorkflowHost>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        registerWorkflow(host);
        host.OnStepError += (wf, step, ex) =>
        {
            Console.WriteLine($"[OnStepError] workflow={wf.Id} step={step.Id} ex={ex}");
        };
        return (host, persistence);
    }

    private static async Task<WorkflowInstance> WaitForCompletionOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Status is WorkflowStatus.Complete or WorkflowStatus.Terminated)
            {
                return instance;
            }
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }

    [Fact]
    public async Task Workflow_json_data_round_trips_when_scoped()
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var (host, persistence) = BuildHost(
            "shokunin_serialization", h => h.RegisterWorkflow<ScopedJsonObjectDataWorkflow>());
        _host = host;
        host.Start();

        var workflowId = await host.StartWorkflow(ScopedJsonObjectDataWorkflow.WorkflowId, new JsonObject());

        var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

        instance.Status.Should().Be(WorkflowStatus.Complete);

        // Fresh Mongo re-read -- proves durability, not just an in-memory round-trip.
        var persisted = await persistence.GetWorkflowInstance(workflowId);
        var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;
        data["order"]!["total"]!.GetValue<int>().Should().Be(42);
    }

    [Fact]
    public async Task Other_mongo_documents_are_unaffected_by_the_scope()
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var client = new MongoClient(_fixture.ConnectionString);
        var database = client.GetDatabase("shokunin_serialization_other");
        var collection = database.GetCollection<OtherDoc>("other_docs");

        var doc = new OtherDoc
        {
            Id = ObjectId.GenerateNewId(),
            Payload = new Dictionary<string, object> { ["nested"] = "value" }
        };
        await collection.InsertOneAsync(doc);

        var reread = await collection.Find(x => x.Id == doc.Id).SingleAsync();

        reread.Payload.Should().BeOfType<Dictionary<string, object>>();
        reread.Payload.Should().NotBeOfType<JsonObject>();
        ((IDictionary<string, object>)reread.Payload!)["nested"].Should().Be("value");
    }
}
