using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.ErrorHandling;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Persistence;
using Switchyard.Workflows.Schemas;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Task 4 of the timer-primitives port: the durability proof that a loader-built <c>delay</c> step
/// (<see cref="Loading.Shapes.DelayStrategy"/>, exercised through
/// <see cref="SwitchyardDefinitionLoader.Load"/> -- not a hand-built <see cref="WorkflowDefinition"/>)
/// actually parks in Mongo and resumes correctly across a host process restart. This is the same
/// proof <c>SpikeTimerPrimitivesTests.Delay_parks_in_mongo_and_resumes_after_host_restart</c>
/// established for a hand-built definition (verified green, now superseded here); this permanent
/// test re-derives it end to end through the real JSON loader, so it is evidence about the shipped
/// production path, not just the underlying workflow-core primitive.
/// </summary>
public class TimerDurabilityTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public TimerDurabilityTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors LoaderLeafTests.BuildHost (Mongo, DI-registered loader) and
    // SpikeTimerPrimitivesTests' WaitUntil/WaitForCompletionOrTimeout polling helpers.
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(MongoFixture fixture, string databaseName)
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UseMongoDB(fixture.ConnectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["MarkBefore"] = typeof(MarkBeforeStep),
            ["MarkAfter"] = typeof(MarkAfterStep),
            ["noop"] = typeof(NoopStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<SwitchyardDefinitionLoader>();
        services.AddTransient<MarkBeforeStep>();
        services.AddTransient<MarkAfterStep>();
        services.AddTransient<NoopStep>();

        return services.BuildServiceProvider();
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

    private static async Task<WorkflowInstance> WaitUntil(
        IPersistenceProvider persistence, string workflowId, Func<JObject, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (instance.Data is JObject data && predicate(data))
            {
                return instance;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException(
            $"Workflow '{workflowId}' never reached the expected condition within {timeout}. " +
            $"Last observed Data: {instance?.Data}");
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies for the JSON workflow below -- plain (whole-document-bound) SchemaStep leaves,
    // each writing a single boolean marker at its declared outputPath.
    // ------------------------------------------------------------------------------------------

    public sealed class MarkBeforeStep : SchemaStep<JObject, bool>
    {
        protected override Task<bool> Execute(JObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    public sealed class MarkAfterStep : SchemaStep<JObject, bool>
    {
        protected override Task<bool> Execute(JObject input, IStepExecutionContext ctx) => Task.FromResult(true);
    }

    [Fact]
    public async Task Delay_parks_in_mongo_and_resumes_after_host_restart()
    {
        const string json = """
        {
          "id": "loader-delay-restart",
          "version": 1,
          "steps": [
            { "id": "before", "stepType": "MarkBefore", "outputPath": "$.before", "next": "d" },
            { "id": "d", "stepType": "noop", "delay": "00:00:04", "next": "after" },
            { "id": "after", "stepType": "MarkAfter", "outputPath": "$.after" }
          ]
        }
        """;

        var delayPeriod = TimeSpan.FromSeconds(4);
        const string definitionId = "loader-delay-restart";
        const string databaseName = "switchyard_timer_delay_restart";

        string workflowId;
        DateTime startedAt;

        // --- host1: start the workflow, let it park on the delay, then kill the host mid-sleep. ---
        using (var provider1 = BuildHost(_fixture, databaseName))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<SwitchyardDefinitionLoader>();
            registry1.RegisterWorkflow(loader1.Load(json));

            host1.Start();
            try
            {
                startedAt = DateTime.UtcNow;
                workflowId = await host1.StartWorkflow(definitionId, new JObject());

                var parked = await WaitUntil(
                    persistence1, workflowId,
                    data => data["before"]?.Value<bool>() == true,
                    TimeSpan.FromSeconds(10));

                // Not complete yet -- parked (Runnable, the delay is a Sleep, not a status), not
                // finished. There is no "Sleeping" WorkflowStatus; a parked instance stays Runnable.
                parked.Status.Should().Be(WorkflowStatus.Runnable);
                ((JObject)parked.Data)["after"].Should().BeNull();

                // Give the Delay step's own sleep-persistence a moment to land (the "before" write and
                // the Delay step's Sleep-initiation may be two separate executor iterations) before we
                // simulate process death, so the kill genuinely happens mid-delay, not mid-startup.
                await Task.Delay(500);
            }
            finally
            {
                host1.Stop(); // simulate process death while parked on the delay
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Mongo database, same definition. ---
        using var provider2 = BuildHost(_fixture, databaseName);
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<SwitchyardDefinitionLoader>();
        registry2.RegisterWorkflow(loader2.Load(json));

        host2.Start();
        try
        {
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(15));
            var elapsed = DateTime.UtcNow - startedAt;

            completed.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JObject)completed.Data;
            data["before"]!.Value<bool>().Should().BeTrue();
            data["after"]!.Value<bool>().Should().BeTrue();

            // The timer actually waited out its interval -- it didn't fire early just because a fresh
            // host picked the instance back up.
            elapsed.Should().BeGreaterOrEqualTo(delayPeriod);
        }
        finally
        {
            host2.Stop();
        }
    }
}
