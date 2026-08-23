using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Flurl.Http;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Shokunin.Locking.Postgres;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Definition;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Binding;
using Shokunin.Workflows.ErrorHandling;
using Shokunin.Workflows.Http;
using Shokunin.Workflows.Loading;
using Shokunin.Workflows.Schemas;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 2 of the bonsai-acceptance-test plan -- THE CRUX. Proves (or disproves) that a statechart
/// activity can turn an HTTP response into a distinct terminal outcome event using ONLY DATA (the
/// <c>assess-wf.json</c> fixture), with no domain-specific C#: an <c>http-call</c> step
/// (<see cref="HttpCallStep"/>, Task 1) calls a fake HTTP endpoint returning
/// <c>{"status":"ready"}</c> or <c>{"status":"pending"}</c>, and the loader's EXISTING
/// <c>outcomeFrom</c>/<c>outcomes</c> branching (proved generically by
/// <c>Shokunin.Workflows.Tests.LoaderBranchingTests</c>) routes to a constant <c>emit-outcome</c>
/// step (<see cref="EmitOutcomeStep"/>, Slice A) producing a terminal <c>{event}</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The testing linchpin.</b> <c>assess-wf</c> runs through a real <see cref="IWorkflowHost"/> on
/// workflow-core's BACKGROUND threads, where Flurl's <c>HttpTest</c> ambient <c>AsyncLocal</c>
/// context does not reach -- using it here would let the call escape to the real network. Instead
/// this test registers a DI <see cref="IFlurlClient"/> backed by a fake, thread-agnostic
/// <see cref="HttpMessageHandler"/> (<see cref="QueueHandler"/>) that returns a canned JSON body
/// regardless of which thread the request runs on.
/// </para>
/// <para>
/// <b>The one deviation from the brief's sketch: <c>outcomeFrom</c> needs a <c>"$."</c> prefix.</b>
/// The brief's draft <c>assess-wf.json</c> used a bare <c>outcomeFrom: "response.body.status"</c>
/// (no <c>$</c> prefix, on the theory that <c>outcomeFrom</c> is a pure JMESPath expression under
/// <c>inputLanguage: "jmespath"</c>). That form loads and *would* evaluate correctly at runtime, but
/// it fails at LOAD TIME: <c>SchemaStepBuilder.ValidateEnumExhaustiveness</c> ->
/// <c>StepSchema.IsRoutingEnumStringSerialized</c> -> <c>RelativizeOutcomePath</c> parses the RAW
/// <c>outcomeFrom</c> string through <c>ParseSimpleLocationPath</c> (a JSONPath-only,
/// <c>inputLanguage</c>-BLIND grammar requiring a leading <c>$</c>) purely to check whether it names a
/// string-enum property for exhaustiveness -- it throws <c>InvalidOperationException</c> ("must start
/// with '$'") before ever reaching the "not an enum, skip" (null) branch its own remarks describe.
/// Confirmed empirically (a throwaway probe against <see cref="Shokunin.Workflows.Binding.JmesPathBinder"/>,
/// removed before this commit) that DevLab.JmesPath itself treats a leading <c>$</c> exactly like
/// <c>@</c> (JMESPath's current-node reference) when chained with a dot (<c>"$.a.b"</c> and <c>"a.b"</c>
/// both select the same value; <c>"$"</c> alone selects the whole document; <c>"$a.b"</c>, with no dot,
/// is a genuine parse error) -- so <c>"$.response.body.status"</c> both satisfies the load-time
/// JSONPath-shaped check (which then walks <c>HttpCallOut</c>'s schema, finds no enum at that
/// relativized location since <c>Body</c> is an open <c>JToken</c>, and correctly SKIPS
/// exhaustiveness) AND evaluates identically to the brief's bare form at runtime. This is pure JSON
/// authoring -- no loader/runtime code changed; see <c>assess-wf.json</c>'s <c>outcomeFrom</c>.
/// </para>
/// </remarks>
public class BonsaiAcceptanceTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public BonsaiAcceptanceTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// A stateful fake <see cref="HttpMessageHandler"/>: returns each queued JSON body in order,
    /// then keeps returning the last one for any further calls. Thread-agnostic (no
    /// <c>AsyncLocal</c>/ambient state), unlike Flurl's <c>HttpTest</c> -- this is what lets it
    /// answer a call made from workflow-core's background dispatcher thread.
    /// </summary>
    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<string> _bodies;

        public QueueHandler(params string[] jsonBodies) => _bodies = new Queue<string>(jsonBodies);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = _bodies.Count > 1 ? _bodies.Dequeue() : _bodies.Peek();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>
    /// Host construction -- mirrors <c>DurableTransitionTests.BuildHost</c>'s loader-plumbing block,
    /// minus the statechart-specific pieces this pure-loader workflow does not need. Registers both
    /// stepTypes (<c>http-call</c> -&gt; <see cref="HttpCallStep"/>, <c>emit-outcome</c> -&gt;
    /// <see cref="EmitOutcomeStep"/>) and the fake-handler-backed <see cref="IFlurlClient"/>
    /// singleton <paramref name="flurlClient"/> that <see cref="HttpCallStep"/> resolves via DI.
    /// </summary>
    private static ServiceProvider BuildHost(string connectionString, IFlurlClient flurlClient)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["http-call"] = typeof(HttpCallStep),
            ["emit-outcome"] = typeof(EmitOutcomeStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();

        services.AddSingleton(flurlClient);
        services.AddTransient<HttpCallStep>();
        services.AddTransient<EmitOutcomeStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>
    /// Task 4 -- THE acceptance test's host. Mirrors <see cref="FeatureOnRealActivitiesTests.BuildHost"/>'s
    /// full spine (loader plumbing, statechart durable plumbing, the REAL <see cref="WorkflowActivityLauncher"/>,
    /// the real Postgres-backed lock, <see cref="ActivityOutcomeDispatcher"/>/<see cref="ActivityLifecycleSubscriber"/>,
    /// and the escalation step/workflow registrations -- harmless here since <c>bonsai</c> declares no
    /// deadline) plus this class's <c>http-call</c>/<c>emit-outcome</c> stepType registrations and the DI
    /// <see cref="IFlurlClient"/> singleton <see cref="HttpCallStep"/> resolves.
    /// </summary>
    private static ServiceProvider BuildFullSpineHost(
        string connectionString, StatechartDefinition def, IPathBinder binder, IFlurlClient flurlClient)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        // Loader plumbing -- used to load the real activity JSON definitions (assess-wf/style-wf).
        services.AddSingleton<IBinderRegistry>(new BinderRegistry());
        services.AddSingleton<IStepTypeRegistry>(new StepTypeRegistry(new Dictionary<string, Type>
        {
            ["http-call"] = typeof(HttpCallStep),
            ["emit-outcome"] = typeof(EmitOutcomeStep),
        }));
        services.AddSingleton<IStepSchemaProvider>(new StepSchemaProvider());
        services.AddSingleton<IStepErrorPolicyStore>(new StepErrorPolicyStore());
        services.AddSingleton<ShokuninDefinitionLoader>();
        services.AddSingleton<StepErrorPolicyEnforcer>();

        services.AddSingleton(flurlClient);
        services.AddTransient<HttpCallStep>();
        services.AddTransient<EmitOutcomeStep>();

        // Statechart durable plumbing.
        services.AddSingleton(def);
        services.AddSingleton(binder);
        services.AddSingleton(new TransitionResolver(binder));
        services.AddSingleton(new DataSchemaValidator(def.DataSchema));
        services.AddSingleton<Func<DateTimeOffset>>(() => DateTimeOffset.UtcNow);

        // The REAL launcher -- starts each activity as its own durable workflow-core instance.
        services.AddSingleton<IActivityLauncher, WorkflowActivityLauncher>();

        // The real, distributed lock -- same reason DispatcherLifecycleTests/FeatureOnRealActivitiesTests
        // use it: the off-stack dispatch invariant relies on THIS lock's non-reentrancy.
        services.AddPostgresLocking(connectionString);
        services.AddSingleton<IStatechartDispatcher, StatechartDispatcher>();

        services.AddSingleton<ActivityOutcomeDispatcher>();
        services.AddSingleton<ActivityLifecycleSubscriber>();

        // The footgun (Task 4 of the durability plan): every hand-built, DI-dependent step type
        // TransitionWorkflow references MUST be registered explicitly, or workflow-core silently
        // stalls the instance.
        services.AddTransient<ApplyTransitionStep>();
        services.AddTransient<EnterStateStep>();

        // Escalation registrations -- harmless here since bonsai declares no deadline, but mirrored
        // from FeatureOnRealActivitiesTests.BuildHost for parity with the full spine.
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>
    /// THE acceptance test: <c>bonsai</c> -- a statechart domain authored entirely as JSON
    /// (<c>bonsai.statechart.json</c>, <c>assess-wf.json</c>, <c>style-wf.json</c>) -- walks its full
    /// lifecycle (<c>seedling -&gt; growing -&gt; (self-loop) -&gt; growing -&gt; shaped -&gt; displayed</c>)
    /// end to end through the MERGED Slice A spine on real Postgres. The only manual
    /// <see cref="IStatechartDispatcher.Dispatch"/> call is the human "planted" event; every hop after
    /// that is driven by real activity completions through <see cref="ActivityLifecycleSubscriber"/> --
    /// including the <c>growing</c> self-loop, which the shared, DI-registered <see cref="IFlurlClient"/>
    /// singleton makes work: <see cref="QueueHandler"/> answers the first <c>assess-wf</c> launch (from
    /// the initial <c>planted</c> transition) with <c>{"status":"pending"}</c>, routing
    /// <c>assess.pending</c> back into <c>growing</c>, which re-enters and re-launches <c>assess-wf</c>
    /// (a fresh epoch) -- the SECOND launch then dequeues <c>{"status":"ready"}</c>, routing
    /// <c>assess.ready</c> -&gt; <c>shaped</c>. No bonsai-shaped C# is added anywhere in this test: only
    /// fixture JSON, the generic <see cref="HttpCallStep"/>/<see cref="EmitOutcomeStep"/> step types, and
    /// the existing spine.
    /// </summary>
    [Fact]
    public async Task Bonsai_walks_full_lifecycle_as_data_through_the_spine()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var statechartLoader = new StatechartLoader();
        var def = statechartLoader.Load(File.ReadAllText(Path.Combine("fixtures", "bonsai.statechart.json")));
        var binder = new BinderRegistry().Resolve("jmespath");

        // The shared, singleton queue: the first assess-wf launch dequeues "pending", the second
        // (re-launched on the growing self-loop) dequeues "ready".
        var handler = new QueueHandler("{\"status\":\"pending\"}", "{\"status\":\"ready\"}");
        var flurlClient = new FlurlClient(new HttpClient(handler));

        using var provider = BuildFullSpineHost(connectionString, def, binder, flurlClient);

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var dispatcher = provider.GetRequiredService<IStatechartDispatcher>();
        var loaderSvc = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var subscriber = provider.GetRequiredService<ActivityLifecycleSubscriber>();

        // The two REAL activity workflow definitions (Task 2 fixtures) -- not a scripted launcher.
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "assess-wf.json"))));
        registry.RegisterWorkflow(loaderSvc.Load(File.ReadAllText(Path.Combine("fixtures", "style-wf.json"))));

        registry.RegisterWorkflow(TransitionWorkflow.Build());
        registry.RegisterWorkflow(EscalationTimerWorkflow.Build());
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        // Subscribe BEFORE Start(): a completion that fires before a subscriber is attached is lost.
        subscriber.Subscribe();

        host.Start();
        try
        {
            // Create: sits in 'seedling' (no activity) waiting on the human "planted" event.
            await dispatcher.Create("b1", new JObject { ["cultivar"] = "juniper" });

            using (var seedCheckScope = provider.CreateScope())
            {
                var store = seedCheckScope.ServiceProvider.GetRequiredService<IEntityStore>();
                var seeded = store.Load("b1");
                seeded.Should().NotBeNull();
                seeded!.State.Should().Be("seedling");
                seeded.Status.Should().Be(EntityStatus.WaitingOnHuman);
            }

            // The ONLY manual Dispatch in this test. Every hop after this one is driven entirely by a
            // real activity completing and the subscriber routing that completion back through
            // ActivityOutcomeDispatcher.
            await dispatcher.Dispatch("b1", new StateEvent("planted", By: "user:gardener"));

            EntityInstance? loaded = null;
            string[] hops = Array.Empty<string>();
            var deadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(60));
            while (DateTime.UtcNow < deadline)
            {
                using var pollScope = provider.CreateScope();
                var store = pollScope.ServiceProvider.GetRequiredService<IEntityStore>();
                loaded = store.Load("b1");
                hops = store.Log("b1").Select(r => $"{r.From}-{r.Event}->{r.To}").ToArray();
                if (loaded is { State: "displayed" } && hops.Length >= 4) break;
                await Task.Delay(200);
            }

            loaded.Should().NotBeNull();
            loaded!.State.Should().Be("displayed");
            loaded.Status.Should().Be(EntityStatus.Completed);

            hops.Should().ContainInOrder(
                "seedling-planted->growing",
                "growing-assess.pending->growing",
                "growing-assess.ready->shaped",
                "shaped-styled->displayed");
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// Case A (<c>{"status":"pending"}</c> -&gt; <c>assess.pending</c>) and Case B
    /// (<c>{"status":"ready"}</c> -&gt; <c>assess.ready</c>). Each case gets its own fake handler,
    /// host, and isolated Postgres database.
    /// </summary>
    [Theory]
    [InlineData("{\"status\":\"pending\"}", "assess.pending")]
    [InlineData("{\"status\":\"ready\"}", "assess.ready")]
    public async Task Http_response_status_routes_to_the_matching_terminal_event_as_pure_data(
        string responseBody, string expectedEvent)
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var handler = new QueueHandler(responseBody);
        var flurlClient = new FlurlClient(new HttpClient(handler));

        using var provider = BuildHost(connectionString, flurlClient);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer = provider.GetRequiredService<StepErrorPolicyEnforcer>();

        var json = File.ReadAllText(Path.Combine("fixtures", "assess-wf.json"));
        var definition = loader.Load(json);
        registry.RegisterWorkflow(definition);

        host.OnStepError += enforcer.Handle;
        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("assess-wf", new JObject());

            var instance = await Poll.UntilComplete(persistence, workflowId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));

            instance.Status.Should().Be(WorkflowStatus.Complete);

            var data = instance.Data.Should().BeOfType<JObject>().Subject;
            data["event"].Should().NotBeNull();
            data["event"]!.Value<string>().Should().Be(expectedEvent);
        }
        finally
        {
            host.Stop();
        }
    }

    /// <summary>
    /// Task 3: <c>bonsai.statechart.json</c> loads as pure data through the same
    /// <see cref="StatechartLoader"/> used for <c>feature.statechart.json</c> -- no domain-shaped
    /// C#. Asserts the shape the brief calls out: <c>seedling</c> has no activity (it parks
    /// <c>WaitingOnHuman</c>), <c>growing</c> runs <c>assess-wf</c> with both its outcome edges,
    /// and <c>displayed</c> is terminal.
    /// </summary>
    [Fact]
    public void Bonsai_statechart_loads_with_the_expected_shape()
    {
        var json = File.ReadAllText(Path.Combine("fixtures", "bonsai.statechart.json"));

        var def = new StatechartLoader().Load(json);

        def.EntityType.Should().Be("bonsai");
        def.Initial.Should().Be("seedling");

        def.States.Should().ContainKeys("seedling", "growing", "shaped", "displayed");

        def.States["seedling"].Activity.Should().BeNull();

        var growing = def.States["growing"];
        growing.Activity.Should().Be("assess-wf");
        growing.On.Should().ContainKey("assess.ready");
        growing.On["assess.ready"].Should().ContainSingle(t => t.To == "shaped");
        growing.On.Should().ContainKey("assess.pending");
        growing.On["assess.pending"].Should().ContainSingle(t => t.To == "growing");

        def.States["shaped"].Activity.Should().Be("style-wf");
        def.States["shaped"].On.Should().ContainKey("styled");
        def.States["shaped"].On["styled"].Should().ContainSingle(t => t.To == "displayed");

        def.States["displayed"].Terminal.Should().BeTrue();
    }

    /// <summary>
    /// Task 3: <c>style-wf.json</c> is a one-step emit activity (mirrors <c>build-wf.json</c>) --
    /// it runs to completion and stamps the terminal <c>styled</c> event with no HTTP involved.
    /// Reuses the Task 2 <see cref="BuildHost"/> wiring (which registers <c>emit-outcome</c>
    /// regardless); the DI <see cref="IFlurlClient"/> it requires is supplied but never invoked.
    /// </summary>
    [Fact]
    public async Task Style_wf_runs_to_completion_emitting_the_styled_event()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        var flurlClient = new FlurlClient(new HttpClient(new QueueHandler("{}")));

        using var provider = BuildHost(connectionString, flurlClient);

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        var persistence = provider.GetRequiredService<IPersistenceProvider>();
        var loader = provider.GetRequiredService<ShokuninDefinitionLoader>();
        var enforcer = provider.GetRequiredService<StepErrorPolicyEnforcer>();

        var json = File.ReadAllText(Path.Combine("fixtures", "style-wf.json"));
        var definition = loader.Load(json);
        registry.RegisterWorkflow(definition);

        host.OnStepError += enforcer.Handle;
        host.Start();
        try
        {
            var workflowId = await host.StartWorkflow("style-wf", new JObject());

            var instance = await Poll.UntilComplete(persistence, workflowId, TestTimeouts.ToFinish(TimeSpan.FromSeconds(20)));

            instance.Status.Should().Be(WorkflowStatus.Complete);

            var data = instance.Data.Should().BeOfType<JObject>().Subject;
            data["event"].Should().NotBeNull();
            data["event"]!.Value<string>().Should().Be("styled");
        }
        finally
        {
            host.Stop();
        }
    }
}
