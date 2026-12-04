using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Persistence.Mongo;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Workflows.Tests;

/// <summary>
/// Tests for <see cref="SchemaStep{TInput, TOutput}"/>. Covers the injected <see cref="Binding.IPathBinder"/>
/// (no ctor-resolved <c>IBinderRegistry</c> -- each hand-built step below sets its own
/// <see cref="SchemaStep{TInput, TOutput}.Binder"/> directly, mirroring what
/// <c>ShokuninDefinitionLoader</c> does for a JSON-loaded workflow; see <c>LoaderLeafTests</c>/
/// <c>LoaderBranchingTests</c> for the loader-injected end-to-end proof), a guarded <c>JsonObject</c>
/// cast, and <c>OutputPath</c> always JSONPath regardless of the read <c>Binder</c>'s language.
///
/// <para>
/// All scenarios use one shared <see cref="MongoFixture"/> (class fixture) and register a fresh
/// <see cref="ServiceCollection"/> + unique Mongo database name per test method, mirroring
/// <c>ProgrammaticBranchingTests</c>' polling-completion pattern.
/// </para>
/// </summary>
public class SchemaStepTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public SchemaStepTests(MongoFixture fixture)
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

    /// <summary>
    /// Builds a linear, hand-built <see cref="WorkflowDefinition"/> (no DSL, no
    /// fluent builder) chaining the given step body types in order. Every non-terminal step gets an
    /// explicit null-matching <see cref="ValueOutcome"/> to its successor, because
    /// <see cref="ExecutionResult.Next()"/> sets <c>OutcomeValue = null</c> and workflow-core's
    /// <c>ExecutionResultProcessor</c> only advances a hand-built definition (no fluent
    /// <c>Children</c> wiring) through matching <c>Outcomes</c> -- confirmed by decompiling
    /// <c>WorkflowCore.Services.ExecutionResultProcessor.ProcessExecutionResult</c>.
    /// </summary>
    private static WorkflowDefinition BuildLinearDefinition(string id, params Type[] stepBodyTypes)
    {
        var definition = new WorkflowDefinition
        {
            Id = id,
            Version = 1,
            DataType = typeof(JsonObject),
        };

        for (var i = 0; i < stepBodyTypes.Length; i++)
        {
            var stepType = typeof(WorkflowStep<>).MakeGenericType(stepBodyTypes[i]);
            var step = (WorkflowStep)Activator.CreateInstance(stepType)!;
            step.Id = i;
            step.Name = stepBodyTypes[i].Name;
            step.ExternalId = stepBodyTypes[i].Name;

            if (i < stepBodyTypes.Length - 1)
            {
                step.Outcomes.Add(new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = i + 1,
                    ExternalNextStepId = stepBodyTypes[i + 1].Name,
                });
            }

            definition.Steps.Add(step);
        }

        return definition;
    }

    private static ServiceProvider BuildHost(
        MongoFixture fixture, string databaseName, IBinderRegistry registry, params Type[] stepBodyTypes)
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
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    // ------------------------------------------------------------------------------------------
    // B: OutputPath writes-at-path (always JSONPath). Note: the typed two-step flow this class
    // used to prove here (a step's typed output flowing as JSON into the next step's typed input)
    // is now proven end-to-end, loader-driven, by LoaderLeafTests.Linear_json_workflow_loads_and_binds_typed_dtos
    // -- dropped here rather than duplicated, since ctor-DI-injection of a shared IBinderRegistry
    // (what this section used to demonstrate) is no longer how SchemaStep gets its binder; see this
    // class's remarks.
    // ------------------------------------------------------------------------------------------

    public record ScoreOut(int Value);

    public class OutputPathStep : SchemaStep<JsonObject, ScoreOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("OutputPathStep", "Test step OutputPathStep.", "Test");

        public OutputPathStep()
        {
            Binder = new JsonPathBinder();
            OutputPath = "$.score";
        }

        protected override Task<ScoreOut> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ScoreOut(99));
        }
    }

    [Fact]
    public async Task OutputPath_writes_the_output_dto_at_the_JSONPath_location()
    {
        var registry = new BinderRegistry();

        using var provider = BuildHost(_fixture, "shokunin_schemastep_b", registry, typeof(OutputPathStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "schema-step-output-path";
        workflowRegistry.RegisterWorkflow(BuildLinearDefinition(definitionId, typeof(OutputPathStep)));

        host.Start();
        try
        {
            var seed = new JsonObject { ["other"] = "untouched" };
            var workflowId = await host.StartWorkflow(definitionId, seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data["score"]!["value"]!.GetValue<int>().Should().Be(99);
            data["other"]!.GetValue<string>().Should().Be("untouched");
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // C: OutcomeFrom produces a native ExecutionResult.Outcome. Asserted directly against RunAsync
    // (rather than routing through a full 2-branch host run) since the native
    // outcome-matching mechanism itself is already proven end-to-end by ProgrammaticBranchingTests.
    // ------------------------------------------------------------------------------------------

    public record DecisionOut(string Decision);

    public class OutcomeFromStep : SchemaStep<JsonObject, DecisionOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("OutcomeFromStep", "Test step OutcomeFromStep.", "Test");

        public OutcomeFromStep()
        {
            Binder = new JsonPathBinder();
            OutputPath = "$.score";
            OutcomeFrom = "$.score.decision";
        }

        protected override Task<DecisionOut> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DecisionOut("approve"));
        }
    }

    [Fact]
    public async Task OutcomeFrom_reads_the_post_output_data_and_produces_a_native_outcome()
    {
        var step = new OutcomeFromStep();
        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = new JsonObject() },
        };

        var result = await step.RunAsync(ctx);

        result.Proceed.Should().BeTrue();
        result.OutcomeValue.Should().Be("approve");

        // OutputPath still landed the output DTO at $.score before OutcomeFrom read it back out --
        // proves OutcomeFrom evaluates over the POST-output data, not the pre-output input.
        var data = (JsonObject)ctx.Workflow.Data;
        data["score"]!["decision"]!.GetValue<string>().Should().Be("approve");
    }

    // ------------------------------------------------------------------------------------------
    // D: mixed read/write grammars -- a JMESPath Binder (reads), OutputPath always JSONPath
    // (writes). Proves reads and writes use independent grammars cleanly.
    // ------------------------------------------------------------------------------------------

    public record ResultOut(int Doubled);

    public class MixedGrammarStep : SchemaStep<int, ResultOut>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MixedGrammarStep", "Test step MixedGrammarStep.", "Test");

        public MixedGrammarStep()
        {
            Binder = new JmesPathBinder();
            InputPath = "order.total";
            OutputPath = "$.result";
        }

        protected override Task<ResultOut> Execute(int input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ResultOut(input * 2));
        }
    }

    [Fact]
    public async Task JMESPath_input_language_reads_while_OutputPath_still_writes_via_JSONPath()
    {
        var registry = new BinderRegistry();

        using var provider = BuildHost(_fixture, "shokunin_schemastep_d", registry, typeof(MixedGrammarStep));
        // MixedGrammarStep sets its own Binder = new JmesPathBinder() directly (see this class's
        // remarks) -- `registry` above is only used to build the host's DI container, no longer
        // consulted for this step's binder.
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "schema-step-mixed-grammar";
        workflowRegistry.RegisterWorkflow(BuildLinearDefinition(definitionId, typeof(MixedGrammarStep)));

        host.Start();
        try
        {
            var seed = new JsonObject { ["order"] = new JsonObject { ["total"] = 100 } };
            var workflowId = await host.StartWorkflow(definitionId, seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JsonObject>().Subject;

            data["result"]!["doubled"]!.GetValue<int>().Should().Be(200);
            data["order"]!["total"]!.GetValue<int>().Should().Be(100);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Caveat 3: the guarded JsonObject cast, exercised directly against RunAsync (no host needed).
    // ------------------------------------------------------------------------------------------

    public class GuardedCastStep : SchemaStep<JsonObject, JsonObject>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("GuardedCastStep", "Test step GuardedCastStep.", "Test");

        protected override Task<JsonObject> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(input);
        }
    }

    private sealed record NotAJsonObject(int Value);

    [Fact]
    public async Task RunAsync_throws_a_diagnostic_naming_the_actual_type_when_workflow_data_is_not_a_JsonObject()
    {
        // No Binder set -- irrelevant here: RunAsync's JsonObject guard throws before ReadInput ever
        // calls ResolveReadBinder(), so this step never needs one.
        var step = new GuardedCastStep();
        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = new NotAJsonObject(1) },
        };

        var act = () => step.RunAsync(ctx);

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.Which.Message.Should().Contain(typeof(NotAJsonObject).FullName!);
        exception.Which.Message.Should().Contain("ADR-0003");
    }

    // ------------------------------------------------------------------------------------------
    // ReadInput no-match diagnostic (names the path).
    // ------------------------------------------------------------------------------------------

    public class MissingPathStep : SchemaStep<JsonObject, JsonObject>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("MissingPathStep", "Test step MissingPathStep.", "Test");

        public MissingPathStep()
        {
            Binder = new JsonPathBinder();
            InputPath = "$.nonexistent.path";
        }

        protected override Task<JsonObject> Execute(JsonObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(input);
        }
    }

    [Fact]
    public async Task RunAsync_throws_a_diagnostic_naming_the_path_when_InputPath_does_not_match()
    {
        var step = new MissingPathStep();
        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = new JsonObject() },
        };

        var act = () => step.RunAsync(ctx);

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.Which.Message.Should().Contain("$.nonexistent.path");
    }
}
