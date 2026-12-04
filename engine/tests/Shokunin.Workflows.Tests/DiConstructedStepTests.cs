using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
/// Proves the PRIMARY step-construction path: a <see cref="SchemaStep{TInput, TOutput}"/> subclass
/// with a real constructor dependency is DI-constructed by workflow-core's
/// <c>WorkflowStep.ConstructBody(IServiceProvider)</c> when the step type is registered in DI, and
/// still has its per-instance <c>Inputs</c> (<see cref="SchemaStep{TInput, TOutput}.Binder"/>/
/// <see cref="SchemaStep{TInput, TOutput}.InputPath"/>/<see cref="SchemaStep{TInput, TOutput}.OutputPath"/>)
/// applied and runs correctly through <see cref="ShokuninDefinitionLoader"/>.
/// </summary>
/// <remarks>
/// Decompiling <c>WorkflowCore.Models.WorkflowStep.ConstructBody</c> shows it resolves
/// <c>serviceProvider.GetService(BodyType)</c> FIRST and only falls back to a parameterless
/// <c>Activator.CreateInstance(BodyType)</c> when that returns null -- i.e. a step type registered in
/// DI with constructor dependencies IS DI-constructed, not just Activator-constructed. This guards
/// exactly that guarantee: <see cref="ProbedStep"/> has NO parameterless constructor, so if
/// <c>ConstructBody</c> ever fell back to the Activator path, construction itself would throw and the
/// step would never execute -- making this test's probe assertion impossible to satisfy without
/// genuine DI construction.
/// </remarks>
public class DiConstructedStepTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public DiConstructedStepTests(MongoFixture fixture)
    {
        _fixture = fixture;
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

    private static ServiceProvider BuildHost(
        MongoFixture fixture, string databaseName, IBinderRegistry registry, IStepTypeRegistry stepTypes,
        IExecutionProbe probe, params Type[] stepBodyTypes)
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
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        // The dependency ProbedStep's public constructor requires -- registering it here is what
        // makes GetService(typeof(ProbedStep)) inside ConstructBody able to resolve ProbedStep at all.
        services.AddSingleton(probe);
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    // ------------------------------------------------------------------------------------------
    // A dummy constructor dependency and a recording implementation, plus a SchemaStep subclass
    // whose PUBLIC constructor requires it (and therefore has NO parameterless constructor).
    // ------------------------------------------------------------------------------------------

    public interface IExecutionProbe
    {
        void Record(string stepId);
    }

    public class ExecutionProbe : IExecutionProbe
    {
        private readonly ConcurrentQueue<string> _recorded = new();

        public IReadOnlyCollection<string> Recorded => _recorded;

        public void Record(string stepId) => _recorded.Enqueue(stepId);
    }

    public record ProbeIn(int Value);

    public record ProbeOut(int Value);

    /// <summary>Resolved by the JSON's <c>"stepType": "probed-step"</c>. No parameterless
    /// constructor -- see this class's remarks.</summary>
    public class ProbedStep : SchemaStep<ProbeIn, ProbeOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("ProbedStep", "Test step ProbedStep.", "Test");

        private readonly IExecutionProbe _probe;

        public ProbedStep(IExecutionProbe probe)
        {
            _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        }

        protected override Task<ProbeOut> Execute(ProbeIn input, IStepExecutionContext ctx)
        {
            _probe.Record("step-a");
            return Task.FromResult(new ProbeOut(input.Value + 1));
        }
    }

    /// <summary>
    /// A real, empty-registration <see cref="IServiceProviderIsService"/> for the load-time-only
    /// tests below that construct <see cref="ShokuninDefinitionLoader"/> directly (not
    /// DI-resolved): <c>IsService(...)</c> correctly returns false for every step type, since nothing
    /// is registered in this provider.
    /// </summary>
    private static IServiceProviderIsService NoRegistrationsServiceProviderIsService() =>
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();

    /// <summary>Has a public parameterless constructor -- the Activator fallback in
    /// <c>WorkflowStep.ConstructBody</c> can build it even when unregistered in DI, so
    /// <see cref="ShokuninDefinitionLoader.Load"/> must accept it.</summary>
    public record ParameterlessIn(int Value);

    public record ParameterlessOut(int Value);

    public class ParameterlessStep : SchemaStep<ParameterlessIn, ParameterlessOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("ParameterlessStep", "Test step ParameterlessStep.", "Test");

        protected override Task<ParameterlessOut> Execute(ParameterlessIn input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ParameterlessOut(input.Value));
        }
    }

    [Fact]
    public void Load_fails_fast_when_a_step_type_has_only_a_constructor_dependency_and_is_not_DI_registered()
    {
        const string json = """
        {
          "id": "di-constructed-step-unregistered",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "probed-step", "inputPath": "$.seed", "outputPath": "$.result" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["probed-step"] = typeof(ProbedStep),
        });

        // ProbedStep is deliberately never registered in DI here, and (per this class's remarks) it
        // has no parameterless constructor -- Load() must reject it at LOAD time rather than build a
        // definition that would silently stall the workflow at RUNTIME (GetService returns null, the
        // parameterless Activator fallback throws, the step body never gets built, the instance sits
        // at WorkflowStatus.Runnable forever with no error).
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            NoRegistrationsServiceProviderIsService());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step-a*")
            .Which.Message.Should().Contain(nameof(ProbedStep));
    }

    [Fact]
    public void Load_succeeds_when_a_step_type_is_parameterless_constructible_even_if_not_DI_registered()
    {
        const string json = """
        {
          "id": "parameterless-step-unregistered",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "parameterless-step", "inputPath": "$.seed", "outputPath": "$.result" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["parameterless-step"] = typeof(ParameterlessStep),
        });

        // ParameterlessStep is likewise never registered in DI, but -- unlike ProbedStep -- it has a
        // public parameterless constructor, so the Activator fallback in WorkflowStep.ConstructBody
        // CAN build it at runtime. Load() must NOT reject this: an unregistered-but-parameterless
        // step is the common, legitimate case for a JSON step with no constructor dependencies.
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            NoRegistrationsServiceProviderIsService());

        var definition = loader.Load(json);

        definition.Steps.Should().ContainSingle();
    }

    [Fact]
    public async Task Step_with_a_constructor_dependency_is_DI_constructed_through_the_loader()
    {
        const string json = """
        {
          "id": "di-constructed-step",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "probed-step", "inputPath": "$.seed", "outputPath": "$.result" }
          ]
        }
        """;

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["probed-step"] = typeof(ProbedStep),
        });
        var probe = new ExecutionProbe();

        using var provider = BuildHost(
            _fixture, "shokunin_di_constructed_step", registry, stepTypes, probe, typeof(ProbedStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(json);

        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject { ["seed"] = new JsonObject { ["value"] = 41 } };
            var workflowId = await host.StartWorkflow("di-constructed-step", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            // Proves ConstructBody genuinely DI-constructed ProbedStep: ProbedStep has no
            // parameterless constructor, so the Activator fallback path could never have produced an
            // instance capable of running -- construction itself would have thrown, and the probe
            // would never have been recorded.
            probe.Recorded.Should().ContainSingle().Which.Should().Be("step-a");

            // Fresh read from Mongo -- proves the loader's per-instance Inputs (Binder/inputPath/
            // outputPath) were applied AFTER DI construction: the typed output landed at outputPath.
            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data["result"]!["value"]!.GetValue<int>().Should().Be(42);
        }
        finally
        {
            host.Stop();
        }
    }
}
