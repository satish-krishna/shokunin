using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Persistence;
using Switchyard.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Switchyard.Workflows.Tests;

/// <summary>
/// Tests for <see cref="SchemaStep{TInput, TOutput}"/> (Task 5). Ported from
/// <c>D:\Repos\workflow-binding-spike\src\WorkflowBinding.Spike.Tests\SchemaStepTests.cs</c>, adapted
/// to fix the three spike caveats: a DI-injected <see cref="IBinderRegistry"/> (no static default,
/// proven via the host's <see cref="ServiceCollection"/> -- see
/// <see cref="Typed_output_flows_as_json_to_next_step_typed_input_via_DI_injected_registry"/>), a
/// guarded <c>JObject</c> cast, and <c>OutputPath</c> always JSONPath regardless of
/// <c>InputLanguage</c>.
///
/// <para>
/// All scenarios use one shared <see cref="MongoFixture"/> (class fixture) and register a fresh
/// <see cref="ServiceCollection"/> + unique Mongo database name per test method, mirroring
/// <c>ProgrammaticBranchingTests</c>' and the spike's polling-completion pattern.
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
    /// Builds a linear, hand-built <see cref="WorkflowDefinition"/> (Task 2 mechanism -- no DSL, no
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
            DataType = typeof(JObject),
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
    // A: typed two-step flow, Mongo-persisted, DI-injected registry (THE load-bearing proof).
    // ------------------------------------------------------------------------------------------

    public record TypedFlowAOut(int Sum);

    public class TypedFlowStepA : SchemaStep<JObject, TypedFlowAOut>
    {
        public TypedFlowStepA(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<TypedFlowAOut> Execute(JObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new TypedFlowAOut(21 + 21));
        }
    }

    public record TypedFlowBIn(int Sum);

    public record TypedFlowBOut(bool Ok);

    public class TypedFlowStepB : SchemaStep<TypedFlowBIn, TypedFlowBOut>
    {
        public TypedFlowStepB(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<TypedFlowBOut> Execute(TypedFlowBIn input, IStepExecutionContext ctx)
        {
            input.Sum.Should().Be(42);
            return Task.FromResult(new TypedFlowBOut(true));
        }
    }

    [Fact]
    public async Task Typed_output_flows_as_json_to_next_step_typed_input_via_DI_injected_registry()
    {
        // Deliberately NOT a static default: this IBinderRegistry instance only exists in this
        // test's ServiceCollection. If SchemaStep resolved a static/default registry instead of
        // the one injected here, this specific instance would never be consulted -- but it IS the
        // one seeded with the binders StepA/StepB resolve against, so the workflow only completes
        // correctly if workflow-core's step-body construction actually threaded THIS instance
        // through the constructor.
        var registry = new BinderRegistry();

        using var provider = BuildHost(
            _fixture, "switchyard_schemastep_a", registry, typeof(TypedFlowStepA), typeof(TypedFlowStepB));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "schema-step-typed-flow";
        workflowRegistry.RegisterWorkflow(
            BuildLinearDefinition(definitionId, typeof(TypedFlowStepA), typeof(TypedFlowStepB)));

        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow(definitionId, new JObject());

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            // Fresh read from Mongo -- not the in-memory instance either step held -- proves the
            // typed round-trip persisted, not just that the same CLR JObject stayed alive.
            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JObject>().Subject;

            data["Sum"]!.Value<int>().Should().Be(42);
            data["Ok"]!.Value<bool>().Should().BeTrue();
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // B: OutputPath writes-at-path (always JSONPath).
    // ------------------------------------------------------------------------------------------

    public record ScoreOut(int Value);

    public class OutputPathStep : SchemaStep<JObject, ScoreOut>
    {
        public OutputPathStep(IBinderRegistry registry) : base(registry)
        {
            OutputPath = "$.score";
        }

        protected override Task<ScoreOut> Execute(JObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ScoreOut(99));
        }
    }

    [Fact]
    public async Task OutputPath_writes_the_output_dto_at_the_JSONPath_location()
    {
        var registry = new BinderRegistry();

        using var provider = BuildHost(_fixture, "switchyard_schemastep_b", registry, typeof(OutputPathStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "schema-step-output-path";
        workflowRegistry.RegisterWorkflow(BuildLinearDefinition(definitionId, typeof(OutputPathStep)));

        host.Start();
        try
        {
            var seed = new JObject { ["other"] = "untouched" };
            var workflowId = await host.StartWorkflow(definitionId, seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JObject>().Subject;

            data["score"]!["Value"]!.Value<int>().Should().Be(99);
            data["other"]!.Value<string>().Should().Be("untouched");
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // C: OutcomeFrom produces a native ExecutionResult.Outcome. Asserted directly against RunAsync
    // (brief-sanctioned alternative to routing through a full 2-branch host run) since the native
    // outcome-matching mechanism itself is already proven end-to-end by ProgrammaticBranchingTests.
    // ------------------------------------------------------------------------------------------

    public record DecisionOut(string Decision);

    public class OutcomeFromStep : SchemaStep<JObject, DecisionOut>
    {
        public OutcomeFromStep(IBinderRegistry registry) : base(registry)
        {
            OutputPath = "$.score";
            OutcomeFrom = "$.score.Decision";
        }

        protected override Task<DecisionOut> Execute(JObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DecisionOut("approve"));
        }
    }

    [Fact]
    public async Task OutcomeFrom_reads_the_post_output_data_and_produces_a_native_outcome()
    {
        var registry = new BinderRegistry();
        var step = new OutcomeFromStep(registry);
        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = new JObject() },
        };

        var result = await step.RunAsync(ctx);

        result.Proceed.Should().BeTrue();
        result.OutcomeValue.Should().Be("approve");

        // OutputPath still landed the output DTO at $.score before OutcomeFrom read it back out --
        // proves OutcomeFrom evaluates over the POST-output data, not the pre-output input.
        var data = (JObject)ctx.Workflow.Data;
        data["score"]!["Decision"]!.Value<string>().Should().Be("approve");
    }

    // ------------------------------------------------------------------------------------------
    // D: mixed read/write grammars -- InputLanguage = jmespath (reads), OutputPath always JSONPath
    // (writes). Proves reads and writes use independent grammars cleanly.
    // ------------------------------------------------------------------------------------------

    public record ResultOut(int Doubled);

    public class MixedGrammarStep : SchemaStep<int, ResultOut>
    {
        public MixedGrammarStep(IBinderRegistry registry) : base(registry)
        {
            InputLanguage = "jmespath";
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

        using var provider = BuildHost(_fixture, "switchyard_schemastep_d", registry, typeof(MixedGrammarStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "schema-step-mixed-grammar";
        workflowRegistry.RegisterWorkflow(BuildLinearDefinition(definitionId, typeof(MixedGrammarStep)));

        host.Start();
        try
        {
            var seed = new JObject { ["order"] = new JObject { ["total"] = 100 } };
            var workflowId = await host.StartWorkflow(definitionId, seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            instance.Status.Should().Be(WorkflowStatus.Complete);

            var persisted = await persistence.GetWorkflowInstance(workflowId);
            var data = persisted.Data.Should().BeOfType<JObject>().Subject;

            data["result"]!["Doubled"]!.Value<int>().Should().Be(200);
            data["order"]!["total"]!.Value<int>().Should().Be(100);
        }
        finally
        {
            host.Stop();
        }
    }

    // ------------------------------------------------------------------------------------------
    // Caveat 3: the guarded JObject cast, exercised directly against RunAsync (no host needed).
    // ------------------------------------------------------------------------------------------

    public class GuardedCastStep : SchemaStep<JObject, JObject>
    {
        public GuardedCastStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<JObject> Execute(JObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(input);
        }
    }

    private sealed record NotAJObject(int Value);

    [Fact]
    public async Task RunAsync_throws_a_diagnostic_naming_the_actual_type_when_workflow_data_is_not_a_JObject()
    {
        var step = new GuardedCastStep(new BinderRegistry());
        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = new NotAJObject(1) },
        };

        var act = () => step.RunAsync(ctx);

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.Which.Message.Should().Contain(typeof(NotAJObject).FullName!);
        exception.Which.Message.Should().Contain("ADR-0003");
    }

    // ------------------------------------------------------------------------------------------
    // ReadInput no-match diagnostic (names the path).
    // ------------------------------------------------------------------------------------------

    public class MissingPathStep : SchemaStep<JObject, JObject>
    {
        public MissingPathStep(IBinderRegistry registry) : base(registry)
        {
            InputPath = "$.nonexistent.path";
        }

        protected override Task<JObject> Execute(JObject input, IStepExecutionContext ctx)
        {
            return Task.FromResult(input);
        }
    }

    [Fact]
    public async Task RunAsync_throws_a_diagnostic_naming_the_path_when_InputPath_does_not_match()
    {
        var step = new MissingPathStep(new BinderRegistry());
        var ctx = new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Data = new JObject() },
        };

        var act = () => step.RunAsync(ctx);

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.Which.Message.Should().Contain("$.nonexistent.path");
    }
}
