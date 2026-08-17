// SPIKE - THROWAWAY, decision-gate proof (Task 7 of the timer-primitives arc). Answers one binary
// question: can WorkflowCore.Primitives.Schedule, wired as a SIBLING FAN-OUT BRANCH (the same
// WorkflowStep<Sequence> mechanism ParallelStrategy uses -- see
// Switchyard.Workflows/Loading/Shapes/ParallelStrategy.cs) rather than a CHAINED CONTAINER (the shape
// SpikeTimerPrimitivesTests.Schedule_runs_deferred_block_while_main_flow_continues proved BLOCKS),
// deliver true detached (fire-and-forget) semantics AND survive a Mongo host restart while parked?
// No production code is touched by this spike. See ROADMAP.md / task-7-brief.md for the decision
// this feeds: GREEN unblocks Task 8 (a real ScheduleStrategy loader port); RED defers `schedule`.
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Switchyard.Workflows.Persistence;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using Xunit;

namespace Switchyard.Workflows.Tests;

public class ScheduleFanoutProofTests : IClassFixture<MongoFixture>
{
    // Guards the widened ObjectSerializer registration below (BuildMongoHost) so a second host build
    // in this process (host2 in Test B, or a second test class run in the same process) does not
    // throw "already a different serializer registered" -- BsonSerializer.TryRegisterSerializer
    // compares by reference, not value, so re-registering a fresh ObjectSerializer instance with the
    // same predicate looks "different" to it even though it is logically identical.
    private static int _objectSerializerWidened;

    private readonly MongoFixture _fixture;

    public ScheduleFanoutProofTests(MongoFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- lifted verbatim in spirit from SpikeTimerPrimitivesTests.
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

        // WALL FOUND, WORKED AROUND (a genuine finding, not fan-out-specific): MongoDB.Driver 2.19+'s
        // ObjectSerializer defaults to a restrictive AllowedTypes filter. Any WorkflowStep with >1
        // Children (the Sequence-container fan-out ParallelStrategy/this proof both use) persists a
        // WorkflowCore.Models.ControlPersistenceData -- a stock workflow-core type the default filter
        // rejects, which parked the very first pointer forever (silently retried, never surfaced past
        // the poller) until this was found via ILogger diagnostics. This registration is a public
        // MongoDB.Driver API call (not a workflow-core fork) that widens the allow-list; it is REQUIRED
        // for this proof's Test B to pass, and is very likely ALSO required for the already-merged
        // parallel/foreach/if/while containers (ADR-0011) to survive Mongo persistence -- none of their
        // existing tests exercise a Mongo host, only in-memory. Flagged in the Task 7 report for
        // follow-up; not this task's job to backfill those tests or wire this into
        // ScopedWorkflowDataSerialization.
        if (System.Threading.Interlocked.Exchange(ref _objectSerializerWidened, 1) == 0)
        {
            MongoDB.Bson.Serialization.BsonSerializer.RegisterSerializer(
                new MongoDB.Bson.Serialization.Serializers.ObjectSerializer(
                    MongoDB.Bson.Serialization.Serializers.ObjectSerializer.AllAllowedTypes));
        }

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
    // The fan-out shape under test, shared by both tests below.
    //
    //   Fork (WorkflowStep<Sequence>, id=0)
    //     Children = [1, 2]   <-- N=2 concurrent branch pointers, mirroring ParallelStrategy exactly
    //     |
    //     +-- branch A: MainContinued (id=1) -- sets $.mainContinued=true, no further Outcomes
    //     |
    //     +-- branch B: Schedule (id=2, WorkflowStep<Schedule>) -- Interval input, its OWN
    //             Children = [3] (the deferred "Do" block), no Outcomes of its own either
    //             |
    //             +-- MarkScheduled (id=3) -- sets $.scheduled=true
    //
    // The critical difference from the spike's BuildScheduleDefinition: there Schedule's OWN
    // Outcomes chained directly to MainContinued (so MainContinued was DOWNSTREAM of Schedule,
    // and blocked on both the interval and the Do-child completing). Here MainContinued is a
    // SIBLING of Schedule under a shared Sequence fork -- never downstream of it.
    // ============================================================================================

    private static WorkflowDefinition BuildScheduleFanoutDefinition(string id, TimeSpan interval)
    {
        var definition = new WorkflowDefinition { Id = id, Version = 1, DataType = typeof(JObject) };

        var fork = new WorkflowStep<Sequence>
        {
            Id = 0,
            Name = "Fork",
            ExternalId = "Fork",
        };
        fork.Children.Add(1); // branch A: main continuation
        fork.Children.Add(2); // branch B: schedule

        var mainContinued = new WorkflowStep<MarkMainContinuedStep>
        {
            Id = 1,
            Name = "MainContinued",
            ExternalId = "MainContinued",
        };

        var schedule = new WorkflowStep<Schedule>
        {
            Id = 2,
            Name = "Schedule",
            ExternalId = "Schedule",
        };
        schedule.Inputs.Add(new MemberMapParameter(
            ConstantSource(interval), (Expression<Func<Schedule, TimeSpan>>)(x => x.Interval)));
        schedule.Children.Add(3);

        var scheduled = new WorkflowStep<MarkScheduledStep>
        {
            Id = 3,
            Name = "MarkScheduled",
            ExternalId = "MarkScheduled",
        };

        definition.Steps.Add(fork);
        definition.Steps.Add(mainContinued);
        definition.Steps.Add(schedule);
        definition.Steps.Add(scheduled);
        return definition;
    }

    public class MarkMainContinuedStep : StepBody
    {
        public override ExecutionResult Run(IStepExecutionContext context)
        {
            ((JObject)context.Workflow.Data)["mainContinued"] = true;
            return ExecutionResult.Next();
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

    // ============================================================================================
    // Test A (detached, in-process): the main flow continues WELL BEFORE the schedule interval
    // elapses -- the exact failure the chained-container spike hit, which the fan-out shape must fix.
    // ============================================================================================

    [Fact]
    public async Task Schedule_fanout_lets_main_flow_continue_immediately()
    {
        using var provider = BuildInMemoryHost(TimeSpan.FromMilliseconds(100));
        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();

        const string definitionId = "proof-schedule-fanout-detached";
        var interval = TimeSpan.FromSeconds(2);
        registry.RegisterWorkflow(BuildScheduleFanoutDefinition(definitionId, interval));

        host.Start();
        try
        {
            var startedAt = DateTime.UtcNow;
            var workflowId = await host.StartWorkflow(definitionId, new JObject());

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
                await Task.Delay(50);
            }

            var completed = await WaitForCompletionOrTimeout(persistence, workflowId, TimeSpan.FromSeconds(10));
            completed.Status.Should().Be(WorkflowStatus.Complete);

            mainContinuedAt.Should().NotBeNull("mainContinued must eventually be set");
            scheduledAt.Should().NotBeNull("scheduled must eventually be set");

            // Diagnostic, on record regardless of which assertion below passes/fails.
            Console.WriteLine(
                $"[PROOF DIAGNOSTIC A] interval={interval}, mainContinuedAt={mainContinuedAt}, scheduledAt={scheduledAt}");

            // DETACHED: main flow continues well before the interval elapses -- not merely "before",
            // but fast (< 1s against a 2s interval), because it is a sibling pointer, never downstream
            // of Schedule's own sleep-and-branch lifecycle.
            mainContinuedAt!.Value.Should().BeLessThan(
                TimeSpan.FromSeconds(1),
                "the main continuation is a sibling fan-out branch, not downstream of Schedule, so it must not wait on the interval at all");
            scheduledAt!.Value.Should().BeGreaterOrEqualTo(
                interval, "the scheduled block must not fire before its own interval");
        }
        finally
        {
            host.Stop();
        }
    }

    // ============================================================================================
    // Test B (durable, Mongo restart): the parked schedule branch survives a host stop/start cycle
    // and still fires after its interval, and the instance still reaches Complete.
    // ============================================================================================

    [Fact]
    public async Task Schedule_fanout_deferred_block_survives_host_restart()
    {
        var interval = TimeSpan.FromSeconds(5);
        const string definitionId = "proof-schedule-fanout-restart";
        const string databaseName = "switchyard_proof_schedule_fanout";

        string workflowId;
        DateTime startedAt;

        // --- host1: start the workflow, let the main branch continue and the schedule branch park,
        // then kill the host well before the interval elapses. ---
        using (var provider1 = BuildMongoHost(_fixture.ConnectionString, databaseName))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var registry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            registry1.RegisterWorkflow(BuildScheduleFanoutDefinition(definitionId, interval));

            host1.Start();
            try
            {
                startedAt = DateTime.UtcNow;
                workflowId = await host1.StartWorkflow(definitionId, new JObject());

                // The main branch must continue essentially immediately -- confirms detachment holds
                // on the Mongo-backed host too, not just in-memory.
                var afterMain = await WaitUntil(
                    persistence1, workflowId,
                    data => data["mainContinued"]?.Value<bool>() == true,
                    TimeSpan.FromSeconds(10));
                var mainContinuedElapsed = DateTime.UtcNow - startedAt;
                mainContinuedElapsed.Should().BeLessThan(
                    TimeSpan.FromSeconds(2), "main branch must continue immediately, well inside the 5s interval");

                // Not complete, not yet scheduled -- parked on the schedule branch, not finished.
                afterMain.Status.Should().Be(WorkflowStatus.Runnable);
                ((JObject)afterMain.Data)["scheduled"].Should().BeNull();

                // Give the Schedule step's own sleep-persistence a moment to land before simulating
                // process death, so the kill genuinely happens mid-park, not mid-startup.
                await Task.Delay(500);
            }
            finally
            {
                host1.Stop(); // simulate process death while the schedule branch is parked
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Mongo database, same definition. ---
        using var provider2 = BuildMongoHost(_fixture.ConnectionString, databaseName);
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var registry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        registry2.RegisterWorkflow(BuildScheduleFanoutDefinition(definitionId, interval));

        host2.Start();
        try
        {
            var completed = await WaitForCompletionOrTimeout(persistence2, workflowId, TimeSpan.FromSeconds(20));
            var elapsed = DateTime.UtcNow - startedAt;

            completed.Status.Should().Be(WorkflowStatus.Complete);
            var data = (JObject)completed.Data;
            data["mainContinued"]!.Value<bool>().Should().BeTrue();
            data["scheduled"]!.Value<bool>().Should().BeTrue();

            // The timer actually waited out its full interval across the restart -- it didn't fire
            // early just because a fresh host picked the instance back up.
            elapsed.Should().BeGreaterOrEqualTo(interval);
        }
        finally
        {
            host2.Stop();
        }
    }
}
