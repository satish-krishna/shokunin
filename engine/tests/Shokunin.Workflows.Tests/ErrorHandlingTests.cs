using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Persistence.Mongo;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Tests for <see cref="ShokuninDefinitionLoader"/>'s step-level <c>onError</c>
/// (ADR-0008). The native mapping (<c>behavior</c>/<c>retryInterval</c>/
/// <c>compensateWith</c> -&gt; <see cref="WorkflowStep.ErrorBehavior"/>/<c>RetryInterval</c>/
/// <c>CompensationStepId</c>) is proven end-to-end by <see cref="Terminate_behavior_ends_workflow_terminated"/>
/// and <see cref="Compensate_behavior_runs_the_named_compensation_step"/>.
/// <para>
/// The engine-enforced <c>maxRetries</c> cap (ADR-0008) is proven end-to-end by
/// <see cref="MaxRetries_caps_native_infinite_retry_and_suspends_on_exhaustion"/>,
/// <see cref="MaxRetries_terminates_on_exhaustion_when_onExhausted_is_terminate"/>, and
/// <see cref="MaxRetries_compensates_on_exhaustion_when_onExhausted_is_compensate"/>, via
/// an <c>IWorkflowHost.OnStepError</c> subscription onto a
/// <c>Shokunin.Workflows.ErrorHandling.StepErrorPolicyEnforcer</c>. This test class plays the HOST
/// role for that wiring (<c>host.OnStepError += enforcer.Handle;</c> in <see cref="AttachErrorPolicyEnforcer"/>)
/// -- the library itself ships no such wiring (ADR-0001: library/service split).
/// </para>
/// <para>
/// The three <c>MaxRetries_*</c> tests assert on <see cref="ExecutionCounter"/> -- a count of ACTUAL
/// <see cref="AlwaysThrowsStep.Execute"/> invocations -- as their primary evidence, not
/// <c>ExecutionPointer.RetryCount</c> alone. <c>RetryCount.Should().Be(maxRetries)</c> is TRUE under
/// an off-by-one bug in the enforcer's cap check (native <c>RetryHandler</c> increments
/// <c>RetryCount</c> on every failure including the
/// first, so the correct escalation point is <c>RetryCount == 1 + maxRetries</c>, not
/// <c>RetryCount == maxRetries</c>) -- so an assertion phrased only in terms of <c>RetryCount</c>
/// could not distinguish "escalated at the right time" from "escalated one execution early". Counting
/// real executions can't make that mistake.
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

    /// <summary>
    /// <paramref name="policyStore"/> is optional: Test B/C (native <c>terminate</c>/<c>compensate</c>
    /// <c>behavior</c>, no <c>maxRetries</c>) don't need <see cref="StepErrorPolicyEnforcer"/> wired at
    /// all -- the loader's required <see cref="IStepErrorPolicyStore"/> constructor dependency still
    /// needs SOME store, but it stays empty and unregistered in DI for those tests. Test A/D/E pass the
    /// SAME <see cref="StepErrorPolicyStore"/> instance both here (so <see cref="StepErrorPolicyEnforcer"/>
    /// can resolve it from DI) and to <see cref="ShokuninDefinitionLoader"/>'s constructor (so the
    /// loader's <c>Load()</c>-time writes land in the store the enforcer reads at runtime) -- see
    /// <see cref="AttachErrorPolicyEnforcer"/>. <paramref name="executionCounter"/> is likewise
    /// optional -- registered as a DI singleton only when a test needs to count ACTUAL
    /// <see cref="AlwaysThrowsStep"/> executions (see this class's remarks); <see cref="AlwaysThrowsStep"/>'s
    /// constructor parameter for it has a default of <c>null</c>, so DI resolves fine without it too.
    /// </summary>
    private static ServiceProvider BuildHost(
        MongoFixture fixture, string databaseName, IBinderRegistry registry, IStepTypeRegistry stepTypes,
        IStepErrorPolicyStore? policyStore, ExecutionCounter? executionCounter, params Type[] stepBodyTypes)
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
        // Register IStepSchemaProvider in the test hosts' ServiceCollection.
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        // IStepErrorPolicyStore is ALWAYS registered (falling back to a
        // fresh, unused store for Test B/C, which need no policy at all) so ShokuninDefinitionLoader
        // can ALWAYS be registered and RESOLVED from this same container -- the loader is never
        // `new`-ed with a separately-constructed store, which is what let the loader's writes and the
        // enforcer's reads silently diverge onto two different store instances before this fix.
        services.AddSingleton<IStepErrorPolicyStore>(policyStore ?? new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();

        if (policyStore is not null)
        {
            services.AddSingleton<StepErrorPolicyEnforcer>();
        }

        if (executionCounter is not null)
        {
            services.AddSingleton(executionCounter);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// The HOST-side wiring assigned to the service, not the library (ADR-0001):
    /// resolves <see cref="StepErrorPolicyEnforcer"/> from DI and attaches it to
    /// <see cref="IWorkflowHost.OnStepError"/>. <c>Shokunin.Workflows.ErrorHandling</c> ships the
    /// mechanism only; it never touches an <see cref="IWorkflowHost"/> itself.
    /// </summary>
    private static void AttachErrorPolicyEnforcer(ServiceProvider provider, IWorkflowHost host)
    {
        var enforcer = provider.GetRequiredService<StepErrorPolicyEnforcer>();
        host.OnStepError += enforcer.Handle;
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies shared by the error-handling JSON workflows below.
    // ------------------------------------------------------------------------------------------

    public record Ignored;

    public record MarkerOut(string Marker);

    /// <summary>
    /// Thread-safe count of how many times <see cref="AlwaysThrowsStep.Execute"/> actually ran.
    /// Registered as a DI singleton (see <see cref="BuildHost"/>) so the SAME instance is handed to
    /// every fresh DI-constructed <see cref="AlwaysThrowsStep"/> across retries -- workflow-core
    /// resolves step bodies from a fresh <c>IServiceScope</c> per execution (see
    /// <c>SchemaStep</c>'s remarks), so an ordinary instance field on the step body itself would not
    /// survive across attempts; only a singleton-registered collaborator does. This is the fix-round's
    /// direct answer to a review-caught fake-green: asserting on <c>ExecutionPointer.RetryCount</c>
    /// alone could not distinguish "escalated after the right number of executions" from "escalated
    /// one execution early" (an off-by-one in the enforcer's cap check made both look identical) --
    /// counting real <see cref="Execute"/> calls cannot make that mistake.
    /// </summary>
    public sealed class ExecutionCounter
    {
        private int _count;

        public int Count => _count;

        public void Increment() => Interlocked.Increment(ref _count);
    }

    /// <summary>A step whose <see cref="Execute"/> ALWAYS throws -- drives the onError behaviors under test.</summary>
    public class AlwaysThrowsStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("AlwaysThrowsStep", "Test step AlwaysThrowsStep.", "Test");

        private readonly ExecutionCounter? _executionCounter;

        /// <summary>
        /// <paramref name="executionCounter"/> defaults to null (not every test needs execution
        /// counting -- see <see cref="BuildHost"/>'s remarks); the default lets DI construct this step
        /// even when no <see cref="ExecutionCounter"/> is registered in the container.
        /// </summary>
        public AlwaysThrowsStep(ExecutionCounter? executionCounter = null)
        {
            _executionCounter = executionCounter;
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            _executionCounter?.Increment();
            throw new InvalidOperationException("AlwaysThrowsStep always throws.");
        }
    }

    /// <summary>Resolved by <c>"stepType": "mark-compensated"</c> -- the compensation target for the compensate test.</summary>
    public class MarkCompensatedStep : SchemaStep<Ignored, MarkerOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MarkCompensatedStep", "Test step MarkCompensatedStep.", "Test");

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("compensated"));
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test A -- maxRetries cap, onExhausted: suspend.
    // ------------------------------------------------------------------------------------------

    private const string MaxRetriesSuspendJson = """
    {
      "id": "error-handling-max-retries-suspend",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "poison",
          "stepType": "always-throws",
          "onError": { "behavior": "retry", "retryInterval": "00:00:01", "maxRetries": 2, "onExhausted": "suspend" }
        }
      ]
    }
    """;

    [Fact]
    public async Task MaxRetries_caps_native_infinite_retry_and_suspends_on_exhaustion()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["always-throws"] = typeof(AlwaysThrowsStep),
        });
        var policyStore = new StepErrorPolicyStore();
        var executionCounter = new ExecutionCounter();

        using var provider = BuildHost(
            _fixture, "shokunin_error_handling_max_retries_suspend", registry, stepTypes, policyStore,
            executionCounter, typeof(AlwaysThrowsStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host and
        // (when wired) the StepErrorPolicyEnforcer were resolved from.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(MaxRetriesSuspendJson);
        workflowRegistry.RegisterWorkflow(definition);

        AttachErrorPolicyEnforcer(provider, host);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-max-retries-suspend", new JsonObject());

            var instance = await WaitForStatusOrTimeout(
                persistence, workflowId, TimeSpan.FromSeconds(15), WorkflowStatus.Suspended);

            instance.Status.Should().Be(WorkflowStatus.Suspended);

            // Primary evidence: ACTUAL step-body executions, not RetryCount (see this class's remarks
            // on why RetryCount alone can't catch an off-by-one escalation). maxRetries: 2 -> exactly
            // 1 initial attempt + 2 retries == 3 executions, no more, no fewer.
            executionCounter.Count.Should().Be(3);

            // Secondary/corroborating evidence: native RetryHandler increments RetryCount on EVERY
            // failure including the first, so at the point of escalation RetryCount == 1 + maxRetries
            // == 3 -- NOT maxRetries (2), which is what the pre-fix off-by-one bug produced.
            var pointer = instance.ExecutionPointers.Should().ContainSingle().Subject;
            pointer.RetryCount.Should().Be(3);

            // Bounded-wait re-check: neither the execution count nor RetryCount may keep growing after
            // suspension. A cap that "passes" only because the test's timeout raced a still-looping
            // workflow is exactly the fake-pass this guards against -- and this would also catch a
            // regression back to the `<` operator, since that escalates (and stops) one execution too
            // early, which THIS assertion (an exact count, not just "did it stop eventually") detects.
            await Task.Delay(TimeSpan.FromSeconds(3));
            executionCounter.Count.Should().Be(3);
            var recheck = await persistence.GetWorkflowInstance(workflowId);
            recheck.Status.Should().Be(WorkflowStatus.Suspended);
            recheck.ExecutionPointers.Should().ContainSingle().Which.RetryCount.Should().Be(3);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test D -- maxRetries cap, onExhausted: terminate.
    // ------------------------------------------------------------------------------------------

    private const string MaxRetriesTerminateJson = """
    {
      "id": "error-handling-max-retries-terminate",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "poison",
          "stepType": "always-throws",
          "onError": { "behavior": "retry", "retryInterval": "00:00:01", "maxRetries": 1, "onExhausted": "terminate" }
        }
      ]
    }
    """;

    [Fact]
    public async Task MaxRetries_terminates_on_exhaustion_when_onExhausted_is_terminate()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["always-throws"] = typeof(AlwaysThrowsStep),
        });
        var policyStore = new StepErrorPolicyStore();
        var executionCounter = new ExecutionCounter();

        using var provider = BuildHost(
            _fixture, "shokunin_error_handling_max_retries_terminate", registry, stepTypes, policyStore,
            executionCounter, typeof(AlwaysThrowsStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host and
        // (when wired) the StepErrorPolicyEnforcer were resolved from.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(MaxRetriesTerminateJson);
        workflowRegistry.RegisterWorkflow(definition);

        AttachErrorPolicyEnforcer(provider, host);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-max-retries-terminate", new JsonObject());

            var instance = await WaitForStatusOrTimeout(
                persistence, workflowId, TimeSpan.FromSeconds(15), WorkflowStatus.Terminated);

            instance.Status.Should().Be(WorkflowStatus.Terminated);

            // Primary evidence: ACTUAL step-body executions. maxRetries: 1 -> exactly 1 initial
            // attempt + 1 retry == 2 executions, no more, no fewer.
            executionCounter.Count.Should().Be(2);

            // Secondary/corroborating evidence: RetryCount == 1 + maxRetries == 2 at escalation.
            var pointer = instance.ExecutionPointers.Should().ContainSingle().Subject;
            pointer.RetryCount.Should().Be(2);

            await Task.Delay(TimeSpan.FromSeconds(3));
            executionCounter.Count.Should().Be(2);
            var recheck = await persistence.GetWorkflowInstance(workflowId);
            recheck.Status.Should().Be(WorkflowStatus.Terminated);
            recheck.ExecutionPointers.Should().ContainSingle().Which.RetryCount.Should().Be(2);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test E -- maxRetries cap, onExhausted: compensate. The compensate-on-exhaust path
    // (StepErrorPolicyEnforcer.Compensate) previously had no end-to-end proof, only
    // suspend/terminate did.
    // ------------------------------------------------------------------------------------------

    private const string MaxRetriesCompensateJson = """
    {
      "id": "error-handling-max-retries-compensate",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        {
          "id": "poison",
          "stepType": "always-throws",
          "onError": { "behavior": "retry", "retryInterval": "00:00:01", "maxRetries": 1, "onExhausted": "compensate", "compensateWith": "compensator" }
        },
        { "id": "compensator", "stepType": "mark-compensated", "outputPath": "$.compensation" }
      ]
    }
    """;

    [Fact]
    public async Task MaxRetries_compensates_on_exhaustion_when_onExhausted_is_compensate()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["always-throws"] = typeof(AlwaysThrowsStep),
            ["mark-compensated"] = typeof(MarkCompensatedStep),
        });
        var policyStore = new StepErrorPolicyStore();
        var executionCounter = new ExecutionCounter();

        using var provider = BuildHost(
            _fixture, "shokunin_error_handling_max_retries_compensate", registry, stepTypes, policyStore,
            executionCounter, typeof(AlwaysThrowsStep), typeof(MarkCompensatedStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host and
        // (when wired) the StepErrorPolicyEnforcer were resolved from.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(MaxRetriesCompensateJson);
        workflowRegistry.RegisterWorkflow(definition);

        AttachErrorPolicyEnforcer(provider, host);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-max-retries-compensate", new JsonObject());

            // Compensation does not itself complete/terminate the workflow (same as
            // Compensate_behavior_runs_the_named_compensation_step) -- poll for the marker showing up
            // in Mongo instead of a terminal status.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            JsonObject? data = null;
            while (DateTime.UtcNow < deadline)
            {
                var persisted = await persistence.GetWorkflowInstance(workflowId);
                data = persisted.Data as JsonObject;
                if (data?["compensation"] is not null)
                {
                    break;
                }
                await Task.Delay(100);
            }

            data.Should().NotBeNull();
            data!["compensation"].Should().NotBeNull(
                "the compensateWith step should have run once maxRetries was exhausted");
            data["compensation"]!["marker"]!.GetValue<string>().Should().Be("compensated");

            // Primary evidence: ACTUAL poison-step executions before it escalated to compensation.
            // maxRetries: 1 -> exactly 1 initial attempt + 1 retry == 2 executions.
            executionCounter.Count.Should().Be(2);

            // Bounded-wait re-check: the poison step must not execute again after compensation kicks
            // in -- same anti-fake-pass discipline as Test A/D.
            await Task.Delay(TimeSpan.FromSeconds(3));
            executionCounter.Count.Should().Be(2);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Test B -- terminate (native mapping only).
    // ------------------------------------------------------------------------------------------

    private const string TerminateJson = """
    {
      "id": "error-handling-terminate",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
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
            _fixture, "shokunin_error_handling_terminate", registry, stepTypes, policyStore: null,
            executionCounter: null, typeof(AlwaysThrowsStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host was
        // built from, rather than constructing it by hand with a separately-constructed store.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(TerminateJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-terminate", new JsonObject());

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
    // Test C -- compensate (native mapping only).
    // ------------------------------------------------------------------------------------------

    private const string CompensateJson = """
    {
      "id": "error-handling-compensate",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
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
            _fixture, "shokunin_error_handling_compensate", registry, stepTypes, policyStore: null,
            executionCounter: null, typeof(AlwaysThrowsStep), typeof(MarkCompensatedStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host was
        // built from, rather than constructing it by hand with a separately-constructed store.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(CompensateJson);
        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("error-handling-compensate", new JsonObject());

            // Compensation does not itself complete/terminate the workflow -- poll for the marker
            // showing up in Mongo instead of a terminal status.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            JsonObject? data = null;
            while (DateTime.UtcNow < deadline)
            {
                var persisted = await persistence.GetWorkflowInstance(workflowId);
                data = persisted.Data as JsonObject;
                if (data?["compensation"] is not null)
                {
                    break;
                }
                await Task.Delay(100);
            }

            data.Should().NotBeNull();
            data!["compensation"].Should().NotBeNull("the compensateWith step should have run");
            data["compensation"]!["marker"]!.GetValue<string>().Should().Be("compensated");
        }
        finally
        {
            host.Stop();
        }
    }
}
