using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Persistence;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Tests for <see cref="SwitchyardDefinitionLoader"/>'s Task 8 extension: step-level <c>onError</c>
/// (spec §4.2/§9.4/§9.5, ADR-0008). Part 1 (native mapping: <c>behavior</c>/<c>retryInterval</c>/
/// <c>compensateWith</c> -&gt; <see cref="WorkflowStep.ErrorBehavior"/>/<c>RetryInterval</c>/
/// <c>CompensationStepId</c>) is proven end-to-end by <see cref="Terminate_behavior_ends_workflow_terminated"/>
/// and <see cref="Compensate_behavior_runs_the_named_compensation_step"/>.
/// <para>
/// <see cref="MaxRetries_caps_native_infinite_retry_and_suspends_on_exhaustion"/> (Part 2 -- the
/// engine-enforced <c>maxRetries</c> cap) is written per the brief's TDD steps but left
/// <see cref="FactAttribute.Skip"/>ped: decompiling workflow-core 3.14.0's error pipeline confirmed
/// native <c>Retry</c> is genuinely uncapped (see <c>SwitchyardDefinitionLoader.ApplyOnError</c>'s
/// remarks), and every viable enforcement seam (an additional <c>IWorkflowErrorHandler</c>, a
/// <c>IWorkflowStepMiddleware</c>, or an <c>IWorkflowHost.OnStepError</c> subscriber) requires the
/// consuming app to register/wire a NEW component beyond today's loader-only pattern -- the task-8
/// brief's GATE RULE. This test is ready to un-skip once that seam is implemented per the ruling in
/// the task-8 report; it is NOT a fake pass -- it does not run, so it asserts nothing today.
/// </para>
/// </summary>
public class ErrorHandlingTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public ErrorHandlingTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<WorkflowInstance> WaitForStatusOrTimeout(
        IPersistenceProvider persistence, string workflowId, TimeSpan timeout, params WorkflowStatus[] statuses)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkflowInstance? instance = null;
        while (DateTime.UtcNow < deadline)
        {
            instance = await persistence.GetWorkflowInstance(workflowId);
            if (Array.IndexOf(statuses, instance.Status) >= 0)
            {
                return instance;
            }
            await Task.Delay(100);
        }
        return instance ?? throw new InvalidOperationException("Workflow instance was never persisted.");
    }

    private static ServiceProvider BuildHost(
        MongoFixture fixture, string databaseName, IBinderRegistry registry, IStepTypeRegistry stepTypes,
        params Type[] stepBodyTypes)
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UseMongoDB(fixture.ConnectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });
        services.AddSingleton(registry);
        services.AddSingleton(stepTypes);
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies shared by the error-handling JSON workflows below.
    // ------------------------------------------------------------------------------------------

    public record Ignored;

    public record MarkerOut(string Marker);

    /// <summary>A step whose <see cref="Execute"/> ALWAYS throws -- drives the onError behaviors under test.</summary>
    public class AlwaysThrowsStep : SchemaStep<Ignored, MarkerOut>
    {
        /// <summary>Process-wide execution counter, reset per test via a fresh static via ctor param would
        /// not survive DI construction per execution -- tests instead read
        /// <c>ExecutionPointer.RetryCount</c> off the persisted instance, which workflow-core itself
        /// maintains, rather than relying on an in-process counter (Mongo-verified, matching this
        /// project's existing tests' "fresh read" discipline).</summary>
        public AlwaysThrowsStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            throw new InvalidOperationException("AlwaysThrowsStep always throws.");
        }
    }

    /// <summary>Resolved by <c>"stepType": "mark-compensated"</c> -- the compensation target for the compensate test.</summary>
    public class MarkCompensatedStep : SchemaStep<Ignored, MarkerOut>
    {
        public MarkCompensatedStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("compensated"));
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test A -- maxRetries cap (Part 2, THE GATE). Written per the brief's TDD steps; SKIPPED
    // pending the seam ruling (see this class's remarks and the task-8 report).
    // ------------------------------------------------------------------------------------------

    private const string MaxRetriesJson = """
    {
      "id": "error-handling-max-retries",
      "version": 1,
      "steps": [
        {
          "id": "poison",
          "stepType": "always-throws",
          "onError": { "behavior": "retry", "retryInterval": "00:00:01", "maxRetries": 2, "onExhausted": "suspend" }
        }
      ]
    }
    """;

    [Fact(Skip =
        "Part 2 (maxRetries cap) is gated per the task-8 brief's GATE RULE: decompiled evidence shows " +
        "no enforcement seam needs nothing beyond loader wiring -- every candidate (an additional " +
        "IWorkflowErrorHandler, an IWorkflowStepMiddleware, or an IWorkflowHost.OnStepError subscriber) " +
        "requires the app to register/wire a NEW component. See the task-8 report for the seam decision " +
        "and un-skip this once implemented.")]
    public async Task MaxRetries_caps_native_infinite_retry_and_suspends_on_exhaustion()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["always-throws"] = typeof(AlwaysThrowsStep),
        });

        using var provider = BuildHost(
            _fixture, "switchyard_error_handling_max_retries", registry, stepTypes, typeof(AlwaysThrowsStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = new SwitchyardDefinitionLoader(stepTypes);
        var definition = loader.Load(MaxRetriesJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-max-retries", new JObject());

            var instance = await WaitForStatusOrTimeout(
                persistence, workflowId, TimeSpan.FromSeconds(15), WorkflowStatus.Suspended);

            instance.Status.Should().Be(WorkflowStatus.Suspended);

            var pointer = instance.ExecutionPointers.Should().ContainSingle().Subject;
            // 1 initial attempt + 2 retries == 3 executions total == RetryCount reaches 2 (0-based
            // increments-per-failure) and then STOPS growing -- proving the cap genuinely bounds
            // retries rather than merely happening to be caught mid-loop by the timeout above.
            pointer.RetryCount.Should().Be(2);

            // Bounded-wait re-check: RetryCount must NOT keep growing after suspension. A cap that
            // "passes" only because the test's timeout raced a still-looping workflow is exactly the
            // fake-pass this brief forbids.
            await Task.Delay(TimeSpan.FromSeconds(3));
            var recheck = await persistence.GetWorkflowInstance(workflowId);
            recheck.Status.Should().Be(WorkflowStatus.Suspended);
            recheck.ExecutionPointers.Should().ContainSingle().Which.RetryCount.Should().Be(2);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test B -- terminate (Part 1, native mapping only).
    // ------------------------------------------------------------------------------------------

    private const string TerminateJson = """
    {
      "id": "error-handling-terminate",
      "version": 1,
      "steps": [
        { "id": "poison", "stepType": "always-throws", "onError": { "behavior": "terminate" } }
      ]
    }
    """;

    [Fact]
    public async Task Terminate_behavior_ends_workflow_terminated()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["always-throws"] = typeof(AlwaysThrowsStep),
        });

        using var provider = BuildHost(
            _fixture, "switchyard_error_handling_terminate", registry, stepTypes, typeof(AlwaysThrowsStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = new SwitchyardDefinitionLoader(stepTypes);
        var definition = loader.Load(TerminateJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-terminate", new JObject());

            var instance = await WaitForStatusOrTimeout(
                persistence, workflowId, TimeSpan.FromSeconds(10), WorkflowStatus.Terminated);

            instance.Status.Should().Be(WorkflowStatus.Terminated);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test C -- compensate (Part 1, native mapping only).
    // ------------------------------------------------------------------------------------------

    private const string CompensateJson = """
    {
      "id": "error-handling-compensate",
      "version": 1,
      "steps": [
        {
          "id": "poison",
          "stepType": "always-throws",
          "onError": { "behavior": "compensate", "compensateWith": "compensator" }
        },
        { "id": "compensator", "stepType": "mark-compensated", "outputPath": "$.compensation" }
      ]
    }
    """;

    [Fact]
    public async Task Compensate_behavior_runs_the_named_compensation_step()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["always-throws"] = typeof(AlwaysThrowsStep),
            ["mark-compensated"] = typeof(MarkCompensatedStep),
        });

        using var provider = BuildHost(
            _fixture, "switchyard_error_handling_compensate", registry, stepTypes,
            typeof(AlwaysThrowsStep), typeof(MarkCompensatedStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = new SwitchyardDefinitionLoader(stepTypes);
        var definition = loader.Load(CompensateJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-compensate", new JObject());

            // Compensation does not itself complete/terminate the workflow -- poll for the marker
            // showing up in Mongo instead of a terminal status.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            JObject? data = null;
            while (DateTime.UtcNow < deadline)
            {
                var persisted = await persistence.GetWorkflowInstance(workflowId);
                data = persisted.Data as JObject;
                if (data?["compensation"] is not null)
                {
                    break;
                }
                await Task.Delay(100);
            }

            data.Should().NotBeNull();
            data!["compensation"].Should().NotBeNull("the compensateWith step should have run");
            data["compensation"]!["Marker"]!.Value<string>().Should().Be("compensated");
        }
        finally
        {
            host.Stop();
        }
    }
}
