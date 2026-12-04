using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Persistence.Postgres.Tests;

/// <summary>
/// Task 4 of the statechart-durability plan: the front-loaded risk proof for the design Task 5's
/// transition workflow depends on -- that a running, PERSISTED (Postgres) workflow instance can, from
/// inside one of its own step bodies, call <see cref="IWorkflowHost.StartWorkflow(string, object, System.Guid?)"/>
/// to launch a second workflow instance, and that a THIRD workflow instance (started independently)
/// which parks on <c>waitFor</c> resumes when the SECOND instance's own step calls
/// <see cref="IWorkflowHost.PublishEvent(string, string, object, System.DateTime?)"/> -- composed
/// end-to-end, surviving a host restart, on real Postgres persistence.
/// </summary>
/// <remarks>
/// <para>
/// No existing code exercises this: the kata launcher publishes from a background <see cref="Task"/>,
/// never synchronously inside a step's <c>Run</c>/<c>RunAsync</c>. If <c>StartWorkflow</c>/
/// <c>PublishEvent</c> turned out to be reentrant locks (blocking on the very executor loop the calling
/// step's own instance is being driven by), this test would hang or throw a deadlock/reentrancy error --
/// that would be THE WALL, and Task 5's transition workflow would have to move
/// <c>StartWorkflow</c>/<c>PublishEvent</c> OUT of the workflow steps and into the dispatcher, reacting
/// to the transition workflow's completion instead. Per <c>CLAUDE.md</c>'s one hard rule, no fork of
/// workflow-core is an acceptable fallback -- only "does not compose, redesign around it". PROVEN: it
/// composes cleanly (see the task report) -- the mechanic is host API calls, not reentrant locks.
/// </para>
/// <para>
/// Three workflow instances, three different construction paths, one Postgres database:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>parent</b> -- a hand-built (no loader, mirrors <c>ProgrammaticBranchingTests</c>)
/// single-step <see cref="WorkflowDefinition"/> whose one step is <see cref="StartChildStep"/>, a
/// DI-constructed <see cref="StepBodyAsync"/> injecting <see cref="IWorkflowHost"/> and calling
/// <c>host.StartWorkflow("emit-child", ...)</c> SYNCHRONOUSLY inside <c>RunAsync</c>, then completing.
/// </description></item>
/// <item><description>
/// <b>emit-child</b> -- a loader-built <c>publishEvent</c> leaf (Task 3's <see cref="PublishEventStep"/>
/// shape) that reads its own seeded Data at <c>$.body</c> and calls
/// <c>host.PublishEvent("child.done", "kx", ...)</c> from INSIDE its own step, then completes.
/// </description></item>
/// <item><description>
/// <b>waiter</b> -- a loader-built <c>waitFor</c> leaf (<see cref="EventWaitStep"/>) parked on
/// <c>child.done</c>/<c>kx</c>, landing the published payload at <c>$.got</c>.
/// </description></item>
/// </list>
/// <para>
/// The test itself never calls <c>StartWorkflow</c> for the child, nor <c>PublishEvent</c> -- both
/// happen from WITHIN running step bodies of other instances, which is exactly the mechanic under
/// test. host1 starts the waiter and the parent, then <c>host1.Stop()</c> simulates process death;
/// host2 comes up on the SAME Postgres connection string and the assertion is purely on persisted,
/// observable state (the waiter instance's <see cref="WorkflowStatus"/> and its landed payload) --
/// nothing internal is asserted, matching this repo's "assert observable behavior" rule.
/// </para>
/// </remarks>
public class HostReentrancyOnPostgresTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public HostReentrancyOnPostgresTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------------------------------
    // Shared harness -- mirrors WaitForOnPostgresTests.BuildHost (DI-registered loader, the full
    // engine stack, AddPostgresPersistence). No ScopedWorkflowDataSerialization.EnsureRegistered()
    // call -- that seam is Mongo-only (CLAUDE.md).
    // ------------------------------------------------------------------------------------------

    private static ServiceProvider BuildHost(
        PostgresFixture fixture, IBinderRegistry registry, IStepTypeRegistry stepTypes,
        params Type[] stepBodyTypes)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(fixture.ConnectionString, pollInterval: TimeSpan.FromMilliseconds(250));
        services.AddSingleton(registry);
        services.AddSingleton(stepTypes);
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();
        foreach (var stepBodyType in stepBodyTypes)
        {
            services.AddTransient(stepBodyType);
        }

        return services.BuildServiceProvider();
    }

    // ------------------------------------------------------------------------------------------
    // JSON for the loader-built "emit-child" (publishEvent) and "waiter" (waitFor) instances --
    // mirrors LoaderPublishEventTests' / LoaderWaitForTests' fixtures verbatim in shape.
    // ------------------------------------------------------------------------------------------

    private const string ChildJson = """
    {
      "id": "emit-child",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "emit", "stepType": "noop", "publishEvent": { "event": "child.done", "key": "kx", "payload": "$.body" } }
      ]
    }
    """;

    private const string WaiterJson = """
    {
      "id": "waiter",
      "version": 1,
      "metadata": { "displayName": "Test Workflow", "description": "Test workflow.", "category": "Test" },
      "steps": [
        { "id": "wait", "stepType": "noop", "waitFor": { "event": "child.done", "key": "kx" }, "outputPath": "$.got" }
      ]
    }
    """;

    // ------------------------------------------------------------------------------------------
    // The "parent" workflow -- hand-built, no loader involved (mirrors ProgrammaticBranchingTests):
    // a single Id-0 step whose body injects IWorkflowHost and calls StartWorkflow synchronously.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// DI-constructed (needs <see cref="IWorkflowHost"/> injected, exactly like
    /// <see cref="PublishEventStep"/> does) leaf that calls <c>host.StartWorkflow("emit-child", ...)</c>
    /// from INSIDE its own <c>RunAsync</c> -- the exact "start-from-within-a-running-step" mechanic
    /// this test proves composes on Postgres. Must be DI-registered via <c>AddTransient</c> in
    /// <see cref="BuildHost"/> for every host that runs the "parent" definition -- exactly like
    /// <see cref="PublishEventStep"/> must be registered for every host that runs a loader-built
    /// <c>publishEvent</c> leaf (both have a constructor dependency, so the loader's/registry's
    /// parameterless-fallback construction path cannot build them).
    /// </summary>
    public sealed class StartChildStep : StepBodyAsync
    {
        private readonly IWorkflowHost _host;

        public StartChildStep(IWorkflowHost host) => _host = host;

        public override async Task<ExecutionResult> RunAsync(IStepExecutionContext ctx)
        {
            var childData = new JsonObject { ["body"] = new JsonObject { ["ok"] = true } };
            await _host.StartWorkflow("emit-child", childData).ConfigureAwait(false);
            return ExecutionResult.Next();
        }
    }

    /// <summary>Hand-built single-step definition -- no fluent builder, no JSON, mirrors <c>ProgrammaticBranchingTests.BuildDefinition</c>.</summary>
    private static WorkflowDefinition BuildParentDefinition()
    {
        var definition = new WorkflowDefinition
        {
            Id = "parent",
            Version = 1,
            DataType = typeof(JsonObject),
        };

        definition.Steps.Add(new WorkflowStep<StartChildStep>
        {
            Id = 0,
            Name = "StartChild",
            ExternalId = "StartChild",
        });

        return definition;
    }

    /// <summary>
    /// The core proof. host1: registers the parent (hand-built), the child + waiter (loader-built),
    /// starts the waiter then the parent, lets the parent's step start the child (which publishes),
    /// then <c>host1.Stop()</c> simulates process death. host2: a FRESH host/DI-container on the SAME
    /// Postgres connection string -- the test asserts the waiter reached <see cref="WorkflowStatus.Complete"/>
    /// with the child's payload landed at <c>$.got</c>, with NO further action taken by the test itself
    /// (both <c>StartWorkflow</c> and <c>PublishEvent</c> already happened, from inside steps, before
    /// host1 stopped).
    /// </summary>
    [Fact]
    public async Task Start_and_publish_from_within_a_durable_workflow_compose_and_survive_restart_on_postgres()
    {
        var registry = new BinderRegistry();
        var stepTypes = new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["noop"] = typeof(NoopMarkerStep),
        });

        string waiterId;

        // --- host1: register parent (hand-built) + child/waiter (loader-built); start waiter, then
        // parent. The parent's own step starts the child; the child's own step publishes the event
        // the waiter is parked on -- all inside running step bodies, none of it driven by the test.
        // Note: StartChildStep (parent) AND PublishEventStep (the loader's publishEvent leaf) both
        // need constructor-injected IWorkflowHost, so both must be DI-registered here. ---
        using (var provider1 = BuildHost(_fixture, registry, stepTypes, typeof(StartChildStep), typeof(PublishEventStep)))
        {
            var host1 = provider1.GetRequiredService<IWorkflowHost>();
            var workflowRegistry1 = provider1.GetRequiredService<IWorkflowRegistry>();
            var persistence1 = provider1.GetRequiredService<IPersistenceProvider>();
            var loader1 = provider1.GetRequiredService<ShokuninDefinitionLoader>();
            var enforcer1 = provider1.GetRequiredService<StepErrorPolicyEnforcer>();

            workflowRegistry1.RegisterWorkflow(loader1.Load(ChildJson));
            workflowRegistry1.RegisterWorkflow(loader1.Load(WaiterJson));
            workflowRegistry1.RegisterWorkflow(BuildParentDefinition());

            host1.OnStepError += enforcer1.Handle;
            host1.Start();
            try
            {
                waiterId = await host1.StartWorkflow("waiter", new JsonObject());
                await host1.StartWorkflow("parent", new JsonObject());

                // Give the executor time to: run the parent's step (which starts the child), run the
                // child's step (which publishes), and land the event on the waiter -- all inside this
                // one host, before it is torn down. This is not the assertion; it just lets the
                // no-forced-restart-needed happy path settle before we simulate process death anyway
                // (the task brief calls for a genuine restart regardless of how far things got).
                await Task.Delay(1500);
            }
            finally
            {
                host1.Stop(); // simulate process death
            }
        }

        // --- host2: a FRESH host/DI-container against the SAME Postgres database. The test calls
        // NEITHER StartWorkflow NOR PublishEvent here -- if the mechanic did not complete before the
        // restart, this host2 section proves nothing further happens without them (which would fail
        // the assertion below), and if it did complete, host2 merely confirms durability. Either way,
        // no test-driven StartWorkflow/PublishEvent call exists past this point. ---
        using var provider2 = BuildHost(_fixture, registry, stepTypes, typeof(StartChildStep), typeof(PublishEventStep));
        var host2 = provider2.GetRequiredService<IWorkflowHost>();
        var workflowRegistry2 = provider2.GetRequiredService<IWorkflowRegistry>();
        var persistence2 = provider2.GetRequiredService<IPersistenceProvider>();
        var loader2 = provider2.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer2 = provider2.GetRequiredService<StepErrorPolicyEnforcer>();

        workflowRegistry2.RegisterWorkflow(loader2.Load(ChildJson));
        workflowRegistry2.RegisterWorkflow(loader2.Load(WaiterJson));
        workflowRegistry2.RegisterWorkflow(BuildParentDefinition());

        host2.OnStepError += enforcer2.Handle;
        host2.Start();
        try
        {
            var completed = await Poll.UntilComplete(persistence2, waiterId, TimeSpan.FromSeconds(20));

            completed.Status.Should().Be(WorkflowStatus.Complete);
            ((JsonObject)completed.Data)["got"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        }
        finally
        {
            host2.Stop();
        }
    }

    /// <summary>Side-effect-free filler leaf for the loader's <c>stepType</c> registry entry -- never
    /// actually runs (both loader-built definitions here are marker leaves: <c>publishEvent</c>/
    /// <c>waitFor</c> shapes replace the declared body type entirely), mirrors
    /// <c>WaitForOnPostgresTests.NoopStep</c>.</summary>
    public sealed class NoopMarkerStep : SchemaStep<JsonObject, object>, Shokunin.Workflows.Metadata.IStepMetadata
    {
        public static Shokunin.Workflows.Metadata.StepMetadata Metadata { get; } = new("NoopMarkerStep", "Test step NoopMarkerStep.", "Test");

        protected override Task<object> Execute(JsonObject input, IStepExecutionContext ctx) => Task.FromResult<object>(new object());
    }
}
