using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Persistence;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.SerializationTests;

/// <summary>
/// A SEPARATE test assembly/process for anything that calls
/// <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/>.
///
/// <para>
/// <b>Why a separate assembly.</b> <c>BsonClassMap</c> freezing is permanent and process-global, with
/// no public "unregister" -- once <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/> has
/// amended <c>WorkflowInstance</c>'s <c>Data</c> member map in this process, that amendment is
/// permanent for the life of the process. Ported ported the reference spike's finding
/// (<c>WorkflowBinding.Spike.ScopedTests</c>) directly: a separate test PROJECT is a separate compiled
/// assembly, and <c>dotnet test</c> runs each test assembly in its own OS process (its own VSTest
/// host), so this class's registration can never collide with <c>Switchyard.Workflows.Tests</c>'s stock,
/// zero-custom-registration Mongo tests, regardless of run order. No <c>ITestCollectionOrderer</c>,
/// <c>[Collection]</c>, or <c>DisableTestParallelization</c> band-aid is needed for this reason.
/// </para>
/// </summary>
public class ScopedWriteNestedValueStep : StepBody
{
    public override ExecutionResult Run(IStepExecutionContext context)
    {
        var data = (JObject)context.Workflow.Data;
        data["order"] = new JObject { ["total"] = 42 };
        return ExecutionResult.Next();
    }
}

public class ScopedJObjectDataWorkflow : IWorkflow<JObject>
{
    public const string WorkflowId = "scoped-jobject-data-workflow";

    public string Id => WorkflowId;
    public int Version => 1;

    public void Build(IWorkflowBuilder<JObject> builder)
    {
        builder.StartWith<ScopedWriteNestedValueStep>();
    }
}

/// <summary>
/// An unrelated Mongo document shape -- NOT a workflow-core type, NOT touched by
/// <see cref="ScopedWorkflowDataSerialization"/> in any way -- used by Test B to prove the scoped
/// registration has no process-wide blast radius. Written/read through a plain MongoDB.Driver
/// <see cref="IMongoCollection{TDocument}"/>, exactly as some other document type living in the same
/// real service's Mongo/process would be.
/// </summary>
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

    /// <summary>
    /// Test A (brief Step 1). Proves JObject-typed <c>WorkflowInstance.Data</c> round-trips through a
    /// fresh Mongo re-read as a real <see cref="JObject"/> (not an ExpandoObject/Dictionary/string
    /// blob), with a nested value intact, under ONLY the SCOPED registration -- no global
    /// <c>BsonDefaults.DynamicDocumentSerializer</c> swap anywhere in this process.
    /// </summary>
    [Fact]
    public async Task Workflow_json_data_round_trips_when_scoped()
    {
        // SCOPED registration only. Must run before anything in this process touches Mongo via
        // WorkflowCore.Persistence.MongoDB -- see ScopedWorkflowDataSerialization's remarks for
        // exactly why (it amends WorkflowInstance's BsonClassMap.Data member in place, before it is
        // frozen). This is the first thing to touch WorkflowInstance persistence in this process.
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var (host, persistence) = BuildHost(
            "switchyard_serialization", h => h.RegisterWorkflow<ScopedJObjectDataWorkflow, JObject>());
        _host = host;
        host.Start();

        var workflowId = await host.StartWorkflow(ScopedJObjectDataWorkflow.WorkflowId, new JObject());

        var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));

        instance.Status.Should().Be(WorkflowStatus.Complete);

        // Fresh Mongo re-read -- proves durability, not just an in-memory round-trip.
        var persisted = await persistence.GetWorkflowInstance(workflowId);
        var data = persisted.Data.Should().BeOfType<JObject>().Subject;
        data["order"]!["total"]!.Value<int>().Should().Be(42);
    }

    /// <summary>
    /// Test B (brief Step 1b) -- the unfakeable no-blast-radius negative. Proves that a completely
    /// unrelated Mongo document type living in the SAME process/registration state as the scoped
    /// <c>WorkflowInstance.Data</c> registration above still decodes its <c>object</c>-typed field with
    /// the STOCK MongoDB.Driver default -- NOT <see cref="JObject"/>. If
    /// <see cref="ScopedWorkflowDataSerialization"/> had instead swapped
    /// <c>BsonDefaults.DynamicDocumentSerializer</c> globally, this assertion would fail.
    /// </summary>
    [Fact]
    public async Task Other_mongo_documents_are_unaffected_by_the_scope()
    {
        // Idempotent/defensive -- see EnsureRegistered's own doc comment. No global swap is ever
        // registered anywhere in this assembly.
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var client = new MongoClient(_fixture.ConnectionString);
        var database = client.GetDatabase("switchyard_serialization_other");
        var collection = database.GetCollection<OtherDoc>("other_docs");

        var doc = new OtherDoc
        {
            Id = ObjectId.GenerateNewId(),
            Payload = new Dictionary<string, object> { ["nested"] = "value" }
        };
        await collection.InsertOneAsync(doc);

        var reread = await collection.Find(x => x.Id == doc.Id).SingleAsync();

        // MongoDB.Driver 3.4.0's stock dynamic-document default for an unregistered,
        // discriminator-less object-typed field is Dictionary<string, object> -- confirmed directly in
        // the reference spike by observing the actual runtime type on the wire. The point of this
        // whole task: it stays that way here too, because ScopedWorkflowDataSerialization never
        // touches BsonDefaults.DynamicDocumentSerializer.
        reread.Payload.Should().BeOfType<Dictionary<string, object>>();
        reread.Payload.Should().NotBeOfType<JObject>();
        ((IDictionary<string, object>)reread.Payload!)["nested"].Should().Be("value");
    }
}
