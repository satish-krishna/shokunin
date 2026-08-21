using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

public sealed class RoundTripWorkflow : IWorkflow<JObject>
{
    public string Id => "pg-roundtrip";
    public int Version => 1;
    public void Build(IWorkflowBuilder<JObject> b) => b.StartWith<RoundTripStep>();
}

public sealed class RoundTripStep : StepBody
{
    public override ExecutionResult Run(IStepExecutionContext ctx)
    {
        ((JObject)ctx.Workflow.Data)["stepAdded"] = new JObject { ["arr"] = new JArray(1, 2, 3) };
        return ExecutionResult.Next();
    }
}

/// <summary>
/// Proves the Task 1 claim as observable behavior on a real backend: a workflow whose
/// <c>Data</c> is a Newtonsoft <see cref="JObject"/> hosts on PostgreSQL through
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
    public async Task JObject_data_round_trips_and_survives_host_restart_on_postgres()
    {
        var seed = new JObject { ["title"] = "Odysseus", ["nested"] = new JObject { ["num"] = 42 }, ["unicode"] = "οδυσσευς" };
        string id;

        using (var p1 = BuildProvider())
        {
            var host = p1.GetRequiredService<IWorkflowHost>();
            host.RegisterWorkflow<RoundTripWorkflow, JObject>();
            host.Start();
            id = await host.StartWorkflow("pg-roundtrip", seed);
            var completed = await Poll.UntilComplete(p1.GetRequiredService<IPersistenceProvider>(), id, TimeSpan.FromSeconds(30));
            host.Stop();
            completed.Status.Should().Be(WorkflowStatus.Complete);
        }
        using (var p2 = BuildProvider())
        {
            var host = p2.GetRequiredService<IWorkflowHost>();
            host.RegisterWorkflow<RoundTripWorkflow, JObject>();
            host.Start();
            var inst = await p2.GetRequiredService<IPersistenceProvider>().GetWorkflowInstance(id);
            host.Stop();
            var d = inst.Data.Should().BeOfType<JObject>().Subject;
            d["title"]!.Value<string>().Should().Be("Odysseus");
            d["nested"]!["num"]!.Value<int>().Should().Be(42);
            d["unicode"]!.Value<string>().Should().Be("οδυσσευς");
            d["stepAdded"]!["arr"]!.Type.Should().Be(JTokenType.Array);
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
