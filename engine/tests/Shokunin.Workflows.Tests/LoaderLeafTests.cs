using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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
/// Tests for <see cref="ShokuninDefinitionLoader"/> -- the custom JSON loader that replaced the
/// former <c>WorkflowCore.DSL</c> package for leaf (non-branching) workflows. Proves the loader parses a
/// v1 JSON envelope, resolves each <c>stepType</c> via <see cref="IStepTypeRegistry"/>, builds a
/// registrable <see cref="WorkflowDefinition"/> entirely from public workflow-core model types (no
/// DSL, no dynamic-LINQ, no quoted-string Inputs), and that the resulting definition runs to
/// completion end-to-end (Mongo-persisted, load-time-resolved <see cref="IBinderRegistry"/> binder
/// injected into each step's <c>Binder</c> property, fresh-read verified) -- proving typed binding
/// AND linear routing both actually work when driven purely from JSON, not hand-built code.
/// </summary>
public class LoaderLeafTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public LoaderLeafTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// A real, empty-registration <see cref="IServiceProviderIsService"/> for the load-time-only tests
    /// below that construct <see cref="ShokuninDefinitionLoader"/> directly (not DI-resolved): every
    /// step type used in those tests has a public parameterless constructor, so
    /// <c>IsService(...)</c> correctly returning false for all of them (nothing is registered) still
    /// lets <c>Load()</c> succeed via the parameterless-constructible branch of the new check.
    /// </summary>
    private static IServiceProviderIsService NoRegistrationsServiceProviderIsService() =>
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();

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
        // Register IStepSchemaProvider in the test hosts' ServiceCollection.
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        // Register IStepErrorPolicyStore and the loader itself as DI
        // singletons so the loader is RESOLVED (not `new`-ed with a separately-constructed store) --
        // structurally guaranteeing this test host's loader and any error-policy enforcer share the
        // same store instance, rather than relying on a caller remembering to pass "the same one".
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Reads the loader's own source text (via <see cref="CallerFilePathAttribute"/> to locate this
    /// test file, then navigating across the engine subtree (engine/tests -> engine -> engine/src) to
    /// the production project -- robust against build-output layout, unlike a path guessed from
    /// <c>AppContext.BaseDirectory</c>) so the "no DSL, no
    /// dynamic-LINQ" assertion below checks the actual shipped implementation, not a description of
    /// it.
    /// </summary>
    private static string ReadLoaderSource([CallerFilePath] string thisFilePath = "")
    {
        var testsProjectDir = Path.GetDirectoryName(thisFilePath)!; // .../engine/tests/Shokunin.Workflows.Tests
        var engineDir = Path.GetDirectoryName(Path.GetDirectoryName(testsProjectDir)!)!; // .../engine (up out of tests/)
        var loaderPath = Path.Combine(engineDir, "src", "Shokunin.Workflows", "Loading", "ShokuninDefinitionLoader.cs");
        return File.ReadAllText(loaderPath);
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies used by the linear JSON workflow below.
    // ------------------------------------------------------------------------------------------

    public record SeedIn(int Value);

    public record SumOut(int Sum);

    /// <summary>Resolved by the JSON's <c>"stepType": "compute-sum"</c>.</summary>
    public class ComputeSumStep : SchemaStep<SeedIn, SumOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("ComputeSumStep", "Test step ComputeSumStep.", "Test");

        protected override Task<SumOut> Execute(SeedIn input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new SumOut(input.Value * 2));
        }
    }

    public record SumIn(int Sum);

    public record DoubledOut(bool Ok, int Sum);

    /// <summary>Resolved by the JSON's <c>"stepType": "double-sum"</c>.</summary>
    public class DoubleSumStep : SchemaStep<SumIn, DoubledOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("DoubleSumStep", "Test step DoubleSumStep.", "Test");

        protected override Task<DoubledOut> Execute(SumIn input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DoubledOut(true, input.Sum));
        }
    }

    [Fact]
    public async Task Linear_json_workflow_loads_and_binds_typed_dtos()
    {
        const string json = """
        {
          "id": "loader-leaf-linear",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "compute-sum", "inputPath": "$.seed", "outputPath": "$.a", "next": "step-b" },
            { "id": "step-b", "stepType": "double-sum", "inputPath": "$.a", "outputPath": "$.b" }
          ]
        }
        """;

        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["compute-sum"] = typeof(ComputeSumStep),
            ["double-sum"] = typeof(DoubleSumStep),
        });

        using var provider = BuildHost(
            _fixture, "shokunin_loader_leaf", registry, stepTypes, typeof(ComputeSumStep), typeof(DoubleSumStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Resolve the loader from the SAME DI container the host was
        // built from, rather than constructing it by hand with a separately-constructed store.
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var definition = loader.Load(json);

        workflowRegistry.RegisterWorkflow(definition);

        host.Start();
        try
        {
            var seed = new JsonObject { ["seed"] = new JsonObject { ["value"] = 21 } };
            var workflowId = await host.StartWorkflow("loader-leaf-linear", seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            // Fresh read from Mongo -- not the in-memory instance either step held -- proves the
            // typed round-trip persisted through the loader-built definition, not just that the
            // same CLR JsonObject stayed alive.
            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data["a"]!["sum"]!.GetValue<int>().Should().Be(42);
            data["b"]!["sum"]!.GetValue<int>().Should().Be(42);
            data["b"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public void Loader_source_uses_no_DSL_and_no_dynamic_LINQ()
    {
        // Strip XML-doc comment lines first: this class's own remarks legitimately name
        // "WorkflowCore.DSL" and "System.Linq.Dynamic.Core" in prose (explaining what it replaces),
        // which would otherwise false-positive this structural check. What matters is actual code:
        // no `using` directive pulling in the DSL's definition-storage namespace or dynamic-LINQ's
        // expression parser, and no reference to its entry point (DynamicClassFactory).
        var codeLines = ReadLoaderSource()
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("///", StringComparison.Ordinal));
        var code = string.Join('\n', codeLines);

        code.Should().NotContain("WorkflowCore.Services.DefinitionStorage");
        code.Should().NotContain("WorkflowCore.DSL");
        code.Should().NotContain("System.Linq.Dynamic");
        code.Should().NotContain("DynamicClassFactory");
    }

    [Fact]
    public void Unknown_stepType_fails_fast_naming_it()
    {
        const string json = """
        {
          "id": "loader-leaf-unknown-steptype",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "does-not-exist" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>());
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            NoRegistrationsServiceProviderIsService());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>().WithMessage("*does-not-exist*");
    }

    [Fact]
    public void Duplicate_step_id_fails_fast_naming_it()
    {
        const string json = """
        {
          "id": "loader-leaf-duplicate-id",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "compute-sum" },
            { "id": "step-a", "stepType": "double-sum" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["compute-sum"] = typeof(ComputeSumStep),
            ["double-sum"] = typeof(DoubleSumStep),
        });
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            NoRegistrationsServiceProviderIsService());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*duplicate step id*step-a*");
    }

    [Fact]
    public void Missing_step_id_fails_fast_naming_the_index()
    {
        // An empty string "id" (present, non-null) -- NOT an omitted "id" key -- is what actually
        // reaches the loader's own null/empty guard: StepDefinition.Id is [JsonProperty(Required =
        // Required.Always)], so an omitted key is intercepted earlier by Newtonsoft's own required-
        // property check (JsonSerializationException, not InvalidOperationException) before the
        // loader's code ever runs. Required.Always means "present and non-null", not "non-empty".
        const string json = """
        {
          "id": "loader-leaf-missing-id",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "", "stepType": "compute-sum" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["compute-sum"] = typeof(ComputeSumStep),
        });
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            NoRegistrationsServiceProviderIsService());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*index 0*has no 'id'*");
    }

    [Fact]
    public void Dangling_next_target_fails_fast_naming_the_step_and_target()
    {
        const string json = """
        {
          "id": "loader-leaf-dangling-next",
          "version": 1,
          "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
          "steps": [
            { "id": "step-a", "stepType": "compute-sum", "next": "does-not-exist" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["compute-sum"] = typeof(ComputeSumStep),
        });
        var loader = new ShokuninDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry(),
            NoRegistrationsServiceProviderIsService());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'step-a'*next*'does-not-exist'*does not match any step id*");
    }
}
