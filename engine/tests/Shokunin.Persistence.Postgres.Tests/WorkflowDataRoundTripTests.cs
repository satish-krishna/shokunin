using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

public sealed class RoundTripWorkflow : IWorkflow
{
    public string Id => "pg-roundtrip";
    public int Version => 1;
    public void Build(IWorkflowBuilder<object> b) => b.StartWith<RoundTripStep>();
}

public sealed class RoundTripStep : StepBody
{
    public override ExecutionResult Run(IStepExecutionContext ctx)
    {
        ((JsonObject)ctx.Workflow.Data)["stepAdded"] = new JsonObject { ["arr"] = new JsonArray(1, 2, 3) };
        return ExecutionResult.Next();
    }
}

/// <summary>
/// Proves the Task 1 claim as observable behavior on a real backend: a workflow whose
/// <c>Data</c> is a Newtonsoft <see cref="JsonObject"/> hosts on PostgreSQL through
/// <see cref="PostgresPersistenceRegistration.AddPostgresPersistence"/>, runs to completion, and
/// its <c>Data</c> -- the seed's nested object/array/non-ASCII members plus a field the step adds
/// mid-run -- survives a full host restart (a fresh <see cref="IServiceProvider"/> against the
/// same connection string, exactly as a process restart would see it).
/// </summary>
public class WorkflowDataRoundTripTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg;
    public WorkflowDataRoundTripTests(PostgresFixture pg) => _pg = pg;

    [Fact]
    public async Task JsonObject_data_round_trips_and_survives_host_restart_on_postgres()
    {
        var seed = new JsonObject { ["title"] = "Odysseus", ["nested"] = new JsonObject { ["num"] = 42 }, ["unicode"] = "οδυσσευς" };
        string id;

        using (var p1 = BuildProvider())
        {
            var host = p1.GetRequiredService<IWorkflowHost>();
            host.RegisterWorkflow<RoundTripWorkflow>();
            host.Start();
            id = await host.StartWorkflow("pg-roundtrip", seed);
            var completed = await Poll.UntilComplete(p1.GetRequiredService<IPersistenceProvider>(), id, TimeSpan.FromSeconds(30));
            host.Stop();
            completed.Status.Should().Be(WorkflowStatus.Complete);
        }
        using (var p2 = BuildProvider())
        {
            var host = p2.GetRequiredService<IWorkflowHost>();
            host.RegisterWorkflow<RoundTripWorkflow>();
            host.Start();
            var inst = await p2.GetRequiredService<IPersistenceProvider>().GetWorkflowInstance(id);
            host.Stop();
            var d = inst.Data.Should().BeOfType<JsonObject>().Subject;
            d["title"]!.GetValue<string>().Should().Be("Odysseus");
            d["nested"]!["num"]!.GetValue<int>().Should().Be(42);
            d["unicode"]!.GetValue<string>().Should().Be("οδυσσευς");
            d["stepAdded"]!["arr"]!.Should().BeOfType<JsonArray>();
        }
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // The poll interval is passed INTO AddPostgresPersistence so it lands inside the same
        // AddWorkflow(...) callback that UsePostgreSQL runs in: workflow-core reads WorkflowOptions
        // at AddWorkflow registration time, so a post-hoc services.Configure<WorkflowOptions>(...)
        // here would not apply (verified in the pre-implementation spike for this task).
        services.AddPostgresPersistence(_pg.ConnectionString, pollInterval: TimeSpan.FromMilliseconds(100));
        return services.BuildServiceProvider();
    }
}
