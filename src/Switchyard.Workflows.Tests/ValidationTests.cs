using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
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
/// Tests for <see cref="SwitchyardDefinitionLoader"/>'s Task 9b extension: load-time validation (spec
/// §6 -- structural checks and, via <see cref="IStepSchemaProvider"/>, enum-exhaustiveness) and the
/// runtime unmatched-outcome fail-fast (spec §7). See the task-9b report for the full accounting of
/// what this loader validates and what it deliberately does not (e.g. inputPath/outputPath-vs-schema
/// compatibility beyond outputPath's syntax).
/// </summary>
public class ValidationTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public ValidationTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Step bodies shared by the load-time-only tests below (no execution -- Load() either throws
    // or it doesn't). A routing enum, string-serialized via StringEnumConverter -- the v1 contract
    // IStepSchemaProvider's exhaustiveness checking requires (StepSchema's remarks).
    // ------------------------------------------------------------------------------------------

    public record DecisionInput(string OrderId);

    [JsonConverter(typeof(StringEnumConverter))]
    public enum Decision
    {
        Approve,
        Reject,
    }

    public record DecisionOutput(Decision Decision);

    /// <summary>Root-merge branching step (no outputPath) -- outcomeFrom resolves as "$.Decision".</summary>
    public class DecideStep : SchemaStep<DecisionInput, DecisionOutput>
    {
        public DecideStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<DecisionOutput> Execute(DecisionInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new DecisionOutput(Decision.Approve));
        }
    }

    // A second TOutput whose routing enum is NOT attributed -- Newtonsoft's default serializer emits
    // it numerically (mirrors StepSchemaTests' NumericDecisionStep). Proves Part A.2's "false" branch
    // (reject a numeric-serialized routing enum) actually fires from the loader, not just from
    // StepSchema in isolation.
    public enum UnattributedDecision
    {
        Approve,
        Reject,
    }

    public record NumericDecisionOutput(UnattributedDecision Decision);

    public class NumericDecideStep : SchemaStep<DecisionInput, NumericDecisionOutput>
    {
        public NumericDecideStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<NumericDecisionOutput> Execute(DecisionInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new NumericDecisionOutput(UnattributedDecision.Approve));
        }
    }

    /// <summary>Trivial marker leaf step -- ignores input entirely, used as branch/next targets.</summary>
    public record Ignored;

    public record MarkerOut(string Marker);

    public class MarkStep : SchemaStep<Ignored, MarkerOut>
    {
        public MarkStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<MarkerOut> Execute(Ignored input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new MarkerOut("marked"));
        }
    }

    /// <summary>
    /// Direct construction (not DI-resolved) is appropriate for the load-time-only tests below: they
    /// never run a host or attach a <see cref="Switchyard.Workflows.ErrorHandling.StepErrorPolicyEnforcer"/>,
    /// so the final pre-merge review's I-2 store-identity footgun cannot manifest here -- that risk is
    /// specifically about a loader's writes and an enforcer's reads landing on two different store
    /// instances, which requires a host+enforcer to exist at all. The Mongo-run runtime test further
    /// down DOES build a host, and DOES resolve its loader from DI accordingly.
    /// </summary>
    private static SwitchyardDefinitionLoader BuildLoader(IStepTypeRegistry stepTypes)
    {
        return new SwitchyardDefinitionLoader(
            stepTypes, new StepErrorPolicyStore(), new StepSchemaProvider(), new BinderRegistry());
    }

    private static IStepTypeRegistry DecideAndMarkStepTypes()
    {
        return new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["decide"] = typeof(DecideStep),
            ["mark"] = typeof(MarkStep),
        });
    }

    // ------------------------------------------------------------------------------------------
    // Part A.1 -- structural (schema-independent) validation.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Empty_envelope_id_fails_fast()
    {
        const string json = """
        {
          "id": "   ",
          "version": 1,
          "steps": [
            { "id": "a", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'id'*empty*whitespace*");
    }

    [Fact]
    public void Step_declaring_both_outcomes_and_next_fails_fast()
    {
        const string json = """
        {
          "id": "validation-outcomes-and-next",
          "version": 1,
          "steps": [
            {
              "id": "a",
              "stepType": "decide",
              "outcomes": { "Approve": "b" },
              "outcomeFrom": "$.Decision",
              "next": "b"
            },
            { "id": "b", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*both*'outcomes'*'next'*");
    }

    [Fact]
    public void Outcomes_without_outcomeFrom_fails_fast()
    {
        const string json = """
        {
          "id": "validation-outcomes-without-outcomeFrom",
          "version": 1,
          "steps": [
            { "id": "a", "stepType": "decide", "outcomes": { "Approve": "b" } },
            { "id": "b", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*'outcomes'*without*'outcomeFrom'*");
    }

    /// <summary>
    /// Final pre-merge review, Important I-1: an unknown workflow-level <c>inputLanguage</c> (e.g. a
    /// typo'd <c>"jsonpatch"</c>) must fail fast at <see cref="SwitchyardDefinitionLoader.Load"/>, per
    /// spec §4.1 ("unknown -&gt; fail-fast at load"). Before this fix the registry was consulted only
    /// at RUNTIME (inside <c>SchemaStep.ResolveReadBinder</c>) on the first step's first read -- and
    /// since that step would declare no <c>onError</c>, native workflow-core's default
    /// <c>ErrorBehavior</c> is UNCAPPED <c>Retry</c>, so the resolve failure would otherwise retry
    /// forever instead of failing the instance once.
    /// </summary>
    [Fact]
    public void Unknown_inputLanguage_fails_fast_at_load()
    {
        const string json = """
        {
          "id": "validation-unknown-input-language",
          "version": 1,
          "inputLanguage": "jsonpatch",
          "steps": [
            { "id": "a", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*validation-unknown-input-language*'jsonpatch'*");
    }

    /// <summary>
    /// Final pre-merge review, Minor M-1: symmetric to the existing
    /// <c>onExhausted: compensate</c>-without-<c>compensateWith</c> load-time rejection -- native
    /// <c>behavior: compensate</c> with no <c>compensateWith</c> target leaves
    /// <c>WorkflowStep.CompensationStepId</c> null, so <c>CompensateHandler</c> would have nothing to
    /// compensate with at runtime. Reject at load instead.
    /// </summary>
    [Fact]
    public void Behavior_compensate_without_compensateWith_fails_fast()
    {
        const string json = """
        {
          "id": "validation-compensate-without-target",
          "version": 1,
          "steps": [
            { "id": "a", "stepType": "mark", "onError": { "behavior": "compensate" } }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*onError.behavior*'compensate'*no*compensateWith*");
    }

    // ------------------------------------------------------------------------------------------
    // Part A.2 -- enum-exhaustiveness (schema-based, via IStepSchemaProvider).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Outcomes_key_not_in_routing_enum_fails_fast()
    {
        const string json = """
        {
          "id": "validation-unknown-outcome-key",
          "version": 1,
          "steps": [
            {
              "id": "a",
              "stepType": "decide",
              "outcomes": { "Approve": "b", "NotAValidDecision": "c" },
              "outcomeFrom": "$.Decision"
            },
            { "id": "b", "stepType": "mark" },
            { "id": "c", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*'NotAValidDecision'*allowed*");
    }

    [Fact]
    public void Non_exhaustive_enum_branch_without_default_fails_fast()
    {
        const string json = """
        {
          "id": "validation-non-exhaustive-no-default",
          "version": 1,
          "steps": [
            {
              "id": "a",
              "stepType": "decide",
              "outcomes": { "Approve": "b" },
              "outcomeFrom": "$.Decision"
            },
            { "id": "b", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*'Reject'*no 'default'*");
    }

    [Fact]
    public void Numeric_serialized_routing_enum_fails_fast()
    {
        const string json = """
        {
          "id": "validation-numeric-enum",
          "version": 1,
          "steps": [
            {
              "id": "a",
              "stepType": "numeric-decide",
              "outcomes": { "Approve": "b", "Reject": "c" },
              "outcomeFrom": "$.Decision"
            },
            { "id": "b", "stepType": "mark" },
            { "id": "c", "stepType": "mark" }
          ]
        }
        """;

        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["numeric-decide"] = typeof(NumericDecideStep),
            ["mark"] = typeof(MarkStep),
        });
        var loader = BuildLoader(stepTypes);

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*string-serialized*StringEnumConverter*");
    }

    [Fact]
    public void Exhaustive_enum_branch_without_default_is_accepted()
    {
        const string json = """
        {
          "id": "validation-exhaustive-no-default",
          "version": 1,
          "steps": [
            {
              "id": "a",
              "stepType": "decide",
              "outcomes": { "Approve": "b", "Reject": "c" },
              "outcomeFrom": "$.Decision"
            },
            { "id": "b", "stepType": "mark" },
            { "id": "c", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().NotThrow();
    }

    [Fact]
    public void Branch_with_default_covering_the_rest_is_accepted()
    {
        const string json = """
        {
          "id": "validation-default-covers-rest",
          "version": 1,
          "steps": [
            {
              "id": "a",
              "stepType": "decide",
              "outcomes": { "Approve": "b" },
              "outcomeFrom": "$.Decision",
              "default": "c"
            },
            { "id": "b", "stepType": "mark" },
            { "id": "c", "stepType": "mark" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().NotThrow();
    }

    // ------------------------------------------------------------------------------------------
    // Part A.3 -- best-effort outputPath syntax (schema-independent; see the task-9b report for the
    // exact tractable/not-tractable accounting).
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Malformed_outputPath_fails_fast_at_load_instead_of_first_execution()
    {
        const string json = """
        {
          "id": "validation-malformed-outputPath",
          "version": 1,
          "steps": [
            { "id": "a", "stepType": "mark", "outputPath": "not-a-jsonpath" }
          ]
        }
        """;

        var loader = BuildLoader(DecideAndMarkStepTypes());

        var act = () => loader.Load(json);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*step 'a'*outputPath*'not-a-jsonpath'*must start with*'$'*");
    }

    // ------------------------------------------------------------------------------------------
    // Part B -- runtime unmatched-outcome fail-fast (Mongo-run: proves the instance genuinely ends
    // errored/terminated, not silently stalled).
    // ------------------------------------------------------------------------------------------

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
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        // Final pre-merge review, I-2: register IStepErrorPolicyStore and the loader itself as DI
        // singletons so the loader is RESOLVED (not `new`-ed with a separately-constructed store).
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<SwitchyardDefinitionLoader>();
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>Non-enum routing DTO -- a plain string field, so Part A cannot validate exhaustiveness
    /// at load (IsRoutingEnumStringSerialized returns null); Part B's runtime guard is the only net.</summary>
    public record ChoiceInput(string Seed);

    public record ChoiceOutput(string Choice);

    public class DecideByStringStep : SchemaStep<ChoiceInput, ChoiceOutput>
    {
        public DecideByStringStep(IBinderRegistry registry) : base(registry)
        {
        }

        protected override Task<ChoiceOutput> Execute(ChoiceInput input, IStepExecutionContext ctx)
        {
            return Task.FromResult(new ChoiceOutput(input.Seed));
        }
    }

    private const string UnmatchedOutcomeJson = """
    {
      "id": "validation-runtime-unmatched-outcome",
      "version": 1,
      "steps": [
        {
          "id": "decide",
          "stepType": "decide-by-string",
          "inputPath": "$.seed",
          "outputPath": "$.decision",
          "outcomes": { "approve": "ship" },
          "outcomeFrom": "$.decision.Choice"
        },
        { "id": "ship", "stepType": "mark", "outputPath": "$.shipped" }
      ]
    }
    """;

    /// <summary>
    /// A branching step with only ONE explicit outcome key ("approve" -> "ship") and no 'default'.
    /// Seeded with "unexpected-value" -- which matches neither the explicit key nor (since there is
    /// none) a default. Native workflow-core would build NO next ExecutionPointer for this: the step
    /// simply ends and the instance sits there forever with nothing left to run and no status change
    /// -- a SILENT STALL, never visible as an error. Proves the loader's Part B guard closes that:
    /// the instance ends TERMINATED (an explicit, queryable failure state), a step-error diagnostic
    /// naming the step and the unmatched value is observed via IWorkflowHost.OnStepError, and -- via
    /// a bounded RE-CHECK after the terminal status is first observed -- that this is a genuine
    /// terminal state, not a race against a still-looping/still-stalled workflow.
    /// </summary>
    [Fact]
    public async Task Unmatched_outcome_with_no_default_ends_the_instance_terminated_not_stalled()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["decide-by-string"] = typeof(DecideByStringStep),
            ["mark"] = typeof(MarkStep),
        });

        using var provider = BuildHost(
            _fixture, "switchyard_validation_runtime_guard", registry, stepTypes,
            typeof(DecideByStringStep), typeof(MarkStep));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var workflowRegistry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        // Final pre-merge review, I-2: resolve the loader from the SAME DI container the host was
        // built from, rather than constructing it by hand with a separately-constructed store.
        var loader = provider.GetRequiredService<SwitchyardDefinitionLoader>();
        var definition = loader.Load(UnmatchedOutcomeJson);
        workflowRegistry.RegisterWorkflow(definition);

        // Capture the actual diagnostic exception via the same seam ErrorHandlingTests uses --
        // OnStepError fires with the real Exception the guard step threw, which is the most direct
        // proof of "a diagnostic naming the step + the unmatched value" available from the public API
        // (WorkflowInstance/ExecutionPointer do not carry the error message themselves; only
        // IPersistenceProvider.PersistErrors -- a write-only method -- and this event do).
        var capturedMessages = new List<string>();
        host.OnStepError += (_, _, exception) => capturedMessages.Add(exception.Message);

        host.Start();
        try
        {
            var seed = new JObject { ["seed"] = new JObject { ["Seed"] = "unexpected-value" } };
            var workflowId = await host.StartWorkflow("validation-runtime-unmatched-outcome", seed);

            // Bounded poll to the FIRST terminal status observed.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            WorkflowInstance? instance = null;
            while (DateTime.UtcNow < deadline)
            {
                instance = await persistence.GetWorkflowInstance(workflowId);
                if (instance.Status is WorkflowStatus.Terminated or WorkflowStatus.Complete)
                {
                    break;
                }

                await Task.Delay(100);
            }

            instance.Should().NotBeNull("the workflow instance should have been persisted");

            // The critical assertion: TERMINATED (an explicit failure state), never COMPLETE (which
            // would mean it wrongly ran to the end) and never left RUNNABLE/SUSPENDED (which would
            // mean it silently stalled instead of failing fast).
            instance!.Status.Should().Be(WorkflowStatus.Terminated,
                "an unmatched outcome with no default must fail the instance, not stall it or let it complete");

            // Diagnostic naming the step + the unmatched value.
            capturedMessages.Should().ContainSingle(
                message => message.Contains("decide") && message.Contains("unexpected-value"),
                "the guard's diagnostic should name the originating step and the unmatched value");

            // Anti-race re-check (same discipline as ErrorHandlingTests' MaxRetries_* tests): re-read
            // from Mongo after a delay and confirm the instance is STILL terminated, has not somehow
            // resumed running, and the guard did not fire again (no retry loop). A test that only
            // checked status once could pass on a race against a workflow that later un-stalls or
            // keeps looping; this cannot.
            await Task.Delay(TimeSpan.FromSeconds(3));
            var recheck = await persistence.GetWorkflowInstance(workflowId);
            recheck.Status.Should().Be(WorkflowStatus.Terminated);
            capturedMessages.Should().HaveCount(1, "the guard step must fail the instance once, not retry or loop");

            // The "ship" branch must NOT have run -- the unmatched value must not have been silently
            // treated as a match for the single explicit "approve" outcome.
            var data = recheck.Data as JObject;
            data?["shipped"].Should().BeNull("the unmatched value must not silently route to any explicit outcome");
        }
        finally
        {
            host.Stop();
        }
    }
}
