// SPIKE - THROWAWAY, delete after the arc. Answers one binary question: can stock workflow-core
// timer primitives (WorkflowCore.Primitives.Delay/Schedule/Recur) be wired into a PROGRAMMATIC
// WorkflowDefinition through the public API only (mirroring ProgrammaticBranchingTests' hand-built
// WorkflowStep<T>/MemberMapParameter/Children pattern, and ForeachStrategy/WhileStrategy's container
// wiring), such that Delay parks-and-resumes across a Mongo host restart, Recur iterates and stops on
// a JMESPath-over-JObject StopCondition, and Schedule runs a deferred block. No production code is
// touched by this spike; see ROADMAP.md for the decision this feeds.
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Binding;
using Switchyard.Workflows.Loading;
using Switchyard.Workflows.Persistence;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class SpikeTimerPrimitivesTests : IClassFixture<MongoFixture>
{
    private readonly MongoFixture _fixture;

    public SpikeTimerPrimitivesTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- lifted verbatim in spirit from LoaderLeafTests/ProgrammaticBranchingTests.
    // ------------------------------------------------------------------------------------------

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

    private static ServiceProvider BuildMongoHost(string connectionString, string databaseName)
    {
        ScopedWorkflowDataSerialization.EnsureRegistered();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options =>
        {
            options.UseMongoDB(connectionString, databaseName);
            options.UsePollInterval(TimeSpan.FromMilliseconds(250));
        });
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildInMemoryHost(TimeSpan pollInterval)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflow(options => options.UsePollInterval(pollInterval));
        return services.BuildServiceProvider();
    }

    // Constant-Input helper, identical in shape to StepInputs.AddConstantObjectInput's source half
    // (production code, Switchyard.Workflows.Loading.StepInputs) -- reproduced locally rather than
    // imported since it is `internal` plumbing wired for the loader's own step-builder call shape,
    // not a general-purpose test helper.
    private static LambdaExpression ConstantSource(object value)
    {
        var dataParam = Expression.Parameter(typeof(object), "data");
        return Expression.Lambda(Expression.Constant(value, typeof(object)), dataParam);
    }

    // ============================================================================================
    // Test 1 (MUST HAVE): Delay parks in Mongo and resumes after a host stop/start cycle.
    // ============================================================================================

    private static WorkflowDefinition BuildDelayDefinition(string id, TimeSpan delayPeriod)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var markBefore = new WorkflowStep<MarkBeforeStep>
        {
            Id = 0,
            Name = "MarkBefore",
            ExternalId = "MarkBefore",
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = 1,
                    ExternalNextStepId = "Delay",
                },
            },
        };

        var delayStep = new WorkflowStep<Delay>
        {
            Id = 1,
            Name = "Delay",
            ExternalId = "Delay",
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = 2,
                    ExternalNextStepId = "MarkAfter",
                },
            },
        };
        delayStep.Inputs.Add(new MemberMapParameter(
            ConstantSource(delayPeriod), (Expression<Func<Delay, TimeSpan>>)(x => x.Period)));

        var markAfter = new WorkflowStep<MarkAfterStep>
        {
            Id = 2,
            Name = "MarkAfter",
            ExternalId = "MarkAfter",
        };

        definition.Steps.Add(markBefore);
        definition.Steps.Add(delayStep);
        definition.Steps.Add(markAfter);
        return definition;
    }

    [Fact]
    public async Task Delay_parks_in_mongo_and_resumes_after_host_restart()
    {
        var delayPeriod = TimeSpan.FromSeconds(4);
        const string definitionId = "spike-delay-restart";
        const string databaseName = "switchyard_spike_delay";

        string workflowId;
        DateTime startedAt;

        // --- host1: start the workflow, let it park on the Delay, then kill the host mid-sleep. ---
        using (var provider1 = BuildMongoHost(_fixture.ConnectionString, databaseName))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            registry1.RegisterWorkflow(BuildDelayDefinition(definitionId, delayPeriod));

            host1.Start();
            try
            {
                startedAt = DateTime.UtcNow;
                workflowId = await host1.StartWorkflow(definitionId, new JObject());

                var parked = await WaitUntil(
                    persistence1, workflowId,
                    data => data["before"]?.Value<bool>() == true,
                    TimeSpan.FromSeconds(10));

                // Not complete yet -- parked, not finished.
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
        using var provider2 = BuildMongoHost(_fixture.ConnectionString, databaseName);
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        registry2.RegisterWorkflow(BuildDelayDefinition(definitionId, delayPeriod));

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

    public class MarkBeforeStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            ((JObject)context.Workflow.Data)["before"] = true;
            return ExecutionResult.Next();
        }
    }

    public class MarkAfterStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            ((JObject)context.Workflow.Data)["after"] = true;
            return ExecutionResult.Next();
        }
    }

    // ============================================================================================
    // Test 2 (SHOULD HAVE): Recur iterates its body and stops when a JMESPath StopCondition flips.
    // ============================================================================================

    private static WorkflowDefinition BuildRecurDefinition(string id, TimeSpan interval, IPathBinder binder)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var recur = new WorkflowStep<Recur>
        {
            Id = 0,
            Name = "Recur",
            ExternalId = "Recur",
        };
        recur.Inputs.Add(new MemberMapParameter(
            ConstantSource(interval), (Expression<Func<Recur, TimeSpan>>)(x => x.Interval)));

        // Same mechanism if/while use (PredicateCondition.BuildSource over the resolved IPathBinder):
        // (object data) => PredicateCondition.ToBool(binder.Select((JObject)data, "done"), ...).
        // Requires "done" to resolve to a real JSON boolean on EVERY iteration (ToBool throws on a
        // non-boolean resolution) -- seeded as `false` up front so the very first evaluation, before
        // the body has run even once, does not throw.
        var stopSource = PredicateCondition.BuildSource(binder, id, "Recur", "done");
        recur.Inputs.Add(new MemberMapParameter(stopSource, (Expression<Func<Recur, bool>>)(x => x.StopCondition)));

        recur.Children.Add(1);

        var increment = new WorkflowStep<IncrementCountStep>
        {
            Id = 1,
            Name = "IncrementCount",
            ExternalId = "IncrementCount",
        };

        definition.Steps.Add(recur);
        definition.Steps.Add(increment);
        return definition;
    }

    [Fact]
    public async Task Recur_iterates_and_stops_when_stopcondition_flips()
    {
        using var provider = BuildInMemoryHost(TimeSpan.FromMilliseconds(200));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "spike-recur-stop";
        var binder = new JmesPathBinder();
        registry.RegisterWorkflow(BuildRecurDefinition(definitionId, TimeSpan.FromSeconds(1), binder));

        host.Start();
        try
        {
            var seed = new JObject { ["count"] = 0, ["done"] = false };
            var workflowId = await host.StartWorkflow(definitionId, seed);

            var instance = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(15));

            instance.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JObject)instance.Data;
            data["count"]!.Value<int>().Should().Be(3, "the body must run exactly 3 times before StopCondition flips true");
            data["done"]!.Value<bool>().Should().BeTrue();
        }
        finally
        {
            host.Stop();
        }
    }

    public class IncrementCountStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            var data = (JObject)context.Workflow.Data;
            var count = (data["count"]?.Value<int>() ?? 0) + 1;
            data["count"] = count;
            if (count >= 3)
            {
                data["done"] = true;
            }
            return ExecutionResult.Next();
        }
    }

    // ============================================================================================
    // Test 3 (SHOULD HAVE): Schedule runs a deferred block while the main flow continues past it.
    // ============================================================================================

    private static WorkflowDefinition BuildScheduleDefinition(string id, TimeSpan interval)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var schedule = new WorkflowStep<Schedule>
        {
            Id = 0,
            Name = "Schedule",
            ExternalId = "Schedule",
            Outcomes = new List<IStepOutcome>
            {
                new ValueOutcome
                {
                    Value = (Expression<Func<object, object>>)(_ => null!),
                    NextStep = 2,
                    ExternalNextStepId = "MainContinued",
                },
            },
        };
        schedule.Inputs.Add(new MemberMapParameter(
            ConstantSource(interval), (Expression<Func<Schedule, TimeSpan>>)(x => x.Interval)));
        schedule.Children.Add(1);

        var scheduled = new WorkflowStep<MarkScheduledStep>
        {
            Id = 1,
            Name = "MarkScheduled",
            ExternalId = "MarkScheduled",
        };

        var mainContinued = new WorkflowStep<MarkMainContinuedStep>
        {
            Id = 2,
            Name = "MainContinued",
            ExternalId = "MainContinued",
        };

        definition.Steps.Add(schedule);
        definition.Steps.Add(scheduled);
        definition.Steps.Add(mainContinued);
        return definition;
    }

    [Fact]
    public async Task Schedule_runs_deferred_block_while_main_flow_continues()
    {
        using var provider = BuildInMemoryHost(TimeSpan.FromMilliseconds(150));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "spike-schedule-deferred";
        var interval = TimeSpan.FromSeconds(2);
        registry.RegisterWorkflow(BuildScheduleDefinition(definitionId, interval));

        host.Start();
        try
        {
            var startedAt = DateTime.UtcNow;
            var workflowId = await host.StartWorkflow(definitionId, new JObject());

            // Capture BOTH markers' arrival timestamps (not just a single pass/fail) so the actual
            // observed Schedule semantics can be reported honestly even if they differ from the
            // "main flow does not wait" expectation.
            TimeSpan? mainContinuedAt = null;
            TimeSpan? scheduledAt = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline && (mainContinuedAt is null || scheduledAt is null))
            {
                var snapshot = await persistence.GetWorkflowInstance(workflowId);
                var data = (JObject)snapshot.Data;
                if (mainContinuedAt is null && data["mainContinued"]?.Value<bool>() == true)
                {
                    mainContinuedAt = DateTime.UtcNow - startedAt;
                }
                if (scheduledAt is null && data["scheduled"]?.Value<bool>() == true)
                {
                    scheduledAt = DateTime.UtcNow - startedAt;
                }
                await Task.Delay(75);
            }

            var completed = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            completed.Status.Should().Be(WorkflowStatus.Complete);

            mainContinuedAt.Should().NotBeNull("mainContinued must eventually be set");
            scheduledAt.Should().NotBeNull("scheduled must eventually be set");

            // Diagnostic only (spike evidence, not an assertion): shows up in test output regardless
            // of which assertion below passes/fails, so the actual observed ordering/timing is on
            // record either way.
            Console.WriteLine(
                $"[SPIKE DIAGNOSTIC] interval={interval}, mainContinuedAt={mainContinuedAt}, scheduledAt={scheduledAt}");

            // EXPECTATION under test, per the spike brief: the main flow continues WELL BEFORE the
            // scheduled interval elapses (i.e. Schedule does not block downstream steps on either the
            // interval or the deferred branch's completion). If this fails, that is a substantive
            // finding about Schedule's actual (possibly blocking) semantics -- report it, do not
            // loosen this assertion to force a pass.
            mainContinuedAt!.Value.Should().BeLessThan(
                interval, "main flow is expected to continue before the schedule interval elapses");
            scheduledAt!.Value.Should().BeGreaterOrEqualTo(
                interval, "the scheduled block must not fire before its own interval");
        }
        finally
        {
            host.Stop();
        }
    }

    public class MarkScheduledStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            ((JObject)context.Workflow.Data)["scheduled"] = true;
            return ExecutionResult.Next();
        }
    }

    public class MarkMainContinuedStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            ((JObject)context.Workflow.Data)["mainContinued"] = true;
            return ExecutionResult.Next();
        }
    }
}
