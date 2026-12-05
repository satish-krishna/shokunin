using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Persistence.Postgres;
using Shokunin.Statecharts.Runtime;
using Shokunin.TestSupport;
using Shokunin.Workflows.Steps;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// Task 8's SPIKE (ADR-0022 carry-forward (d)): can a Runnable workflow-core 3.14.0 instance be found
/// by its <see cref="WorkflowInstance.Reference"/> and terminated, through the PUBLIC API only, on
/// real Postgres? This is the gate for the whole task -- if it fails, cancel-on-exit is NOT built as
/// a workaround (a new per-provider armed-id side store would be disproportionate to what is, today,
/// a BENIGN resource leak -- see <see cref="EscalationMultiDeadlineTests"/>'s remarks).
/// </summary>
/// <remarks>
/// <para>
/// FINDING: decompiling <c>WorkflowCore.dll</c> and <c>WorkflowCore.Persistence.EntityFramework.dll</c>
/// (3.14.0, via <c>ilspycmd</c> against the nuget-cache assemblies) confirms:
/// </para>
/// <list type="number">
/// <item><description><c>IWorkflowController.StartWorkflow(..., string reference)</c> round-trips
/// verbatim onto <c>WorkflowInstance.Reference</c> (<c>WorkflowController.StartWorkflow&lt;TData&gt;</c>
/// sets <c>Reference = reference</c> directly on the new instance) -- option (b) in the brief is
/// confirmed.</description></item>
/// <item><description><c>EntityFrameworkPersistenceProvider.ToPersistable</c>/<c>ToWorkflowInstance</c>
/// (the mapper <c>UsePostgreSQL</c> actually wires in, via <c>EntityFrameworkPersistenceProvider</c>
/// wrapping a Postgres <c>DbContextFactory</c> -- there is no separate "PostgresPersistenceProvider"
/// type) both carry <c>Reference</c> through to/from the <c>PersistedWorkflow.Reference</c> EF column
/// -- it is a real, persisted, round-tripped column, not merely an in-memory field.</description></item>
/// <item><description><c>IWorkflowRepository</c> exposes exactly ONE instance-query method that takes
/// a server-side filter beyond a bare id: the <c>[Obsolete]</c>
/// <c>GetWorkflowInstances(WorkflowStatus? status, string type, DateTime? createdFrom, DateTime?
/// createdTo, int skip, int take)</c>. It has NO <c>reference</c> parameter -- the EF implementation
/// filters server-side on status/type/createdFrom/createdTo only. There is no reference-indexed query
/// in the public surface.</description></item>
/// </list>
/// <para>
/// VERDICT: option (a) is available, with one caveat -- the lookup is "query Runnable instances of
/// this workflow type, then filter the (small) result client-side by <c>Reference</c>", not a direct
/// by-reference query. For this use case that caveat is immaterial: the set of Runnable instances of
/// <see cref="EscalationBridgeWorkflow.Id"/> (or <see cref="EscalationTimerWorkflow.Id"/>) at any
/// moment is bounded by the number of CURRENTLY-armed deadlines across the whole system, not by
/// history -- exactly the "cheaply available" bar the brief set. This test proves the full round
/// trip: start with a reference, find it by that reference through <c>IPersistenceProvider</c>, and
/// <see cref="IWorkflowHost.TerminateWorkflow"/> it into <see cref="WorkflowStatus.Terminated"/>.
/// </para>
/// </remarks>
public class TerminateByReferenceSpikeTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;

    public TerminateByReferenceSpikeTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    // The bridge's Dispatch step (EscalationDispatchStep) is never reached in this spike -- the wait
    // step never sees its event published, so the instance stays parked on Wait until terminated.
    // This double exists purely to satisfy DI construction of that step type.
    private sealed class NoopDispatcher : IStatechartDispatcher
    {
        public Task<string> Create(string id, string definitionId, int definitionVersion, JsonObject data, string? parentId = null) =>
            Task.FromResult(id);
        public Task<DispatchOutcome> Dispatch(string entityId, StateEvent evt) =>
            Task.FromResult(DispatchOutcome.Transitioned);
    }

    private static ServiceProvider BuildHost(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(connectionString, pollInterval: TimeSpan.FromMilliseconds(250));

        services.AddSingleton<IStatechartDispatcher, NoopDispatcher>();
        services.AddTransient<PublishEventStep>();
        services.AddTransient<EscalationDispatchStep>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Runnable_instance_can_be_found_by_reference_and_terminated()
    {
        var connectionString = TestDb.NewIsolatedConnectionString(_fixture.ConnectionString);

        using var provider = BuildHost(connectionString);

        using (var schemaScope = provider.CreateScope())
        {
            var db = schemaScope.ServiceProvider.GetRequiredService<StatechartDbContext>();
            await new EfSchemaInitializer<StatechartDbContext>(db, StatechartSchema.ProbeTable)
                .Initialize(CancellationToken.None);
        }

        var host = provider.GetRequiredService<IWorkflowHost>();
        var registry = provider.GetRequiredService<IWorkflowRegistry>();
        registry.RegisterWorkflow(EscalationBridgeWorkflow.Build());

        const string reference = "e1:0";

        host.Start();
        try
        {
            var startedId = await host.StartWorkflow(EscalationBridgeWorkflow.Id, new JsonObject
            {
                ["entityId"] = "e1",
                ["correlationKey"] = reference,
            }, reference: reference);

            // Let the instance actually reach and park on its Wait step (Runnable, not merely
            // "just written") before querying for it.
            WorkflowInstance? parked = null;
            var pollDeadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < pollDeadline)
            {
                var found = await host.PersistenceStore.GetWorkflowInstance(startedId);
                if (found is { Status: WorkflowStatus.Runnable })
                {
                    parked = found;
                    break;
                }
                await Task.Delay(200);
            }
            parked.Should().NotBeNull("the bridge parks on Wait and never completes on its own");

            // THE SPIKE: locate the Runnable instance by its Reference through the persistence
            // provider's only server-side-filterable instance query -- filter by (status, type)
            // server-side, then match Reference client-side (see class remarks: no reference param
            // exists on this API, but the Runnable set for one workflow type is small by construction).
#pragma warning disable CS0612 // Obsolete: the only public instance-query API with server-side filters
            var runnableBridges = await host.PersistenceStore.GetWorkflowInstances(
                WorkflowStatus.Runnable, EscalationBridgeWorkflow.Id, null, null, 0, 100);
#pragma warning restore CS0612

            var byReference = runnableBridges.Where(i => i.Reference == reference).ToArray();
            byReference.Should().ContainSingle("only the one instance we started carries this reference");
            byReference[0].Id.Should().Be(startedId);

            // TerminateWorkflow (WorkflowController.TerminateWorkflow) takes workflow-core's own
            // internal per-instance lock (SingleNodeLockProvider, single-host in-memory) before it
            // will flip the status -- the same lock the host's background executor briefly holds
            // while re-polling this (parked, but still "active") instance. A single attempt can lose
            // that race, so retry until it wins rather than asserting on the first call.
            var terminateCallSucceeded = false;
            var terminateCallDeadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < terminateCallDeadline)
            {
                if (await host.TerminateWorkflow(byReference[0].Id))
                {
                    terminateCallSucceeded = true;
                    break;
                }
                await Task.Delay(100);
            }
            terminateCallSucceeded.Should().BeTrue("TerminateWorkflow should eventually win the instance lock");

            WorkflowInstance? terminated = null;
            var termDeadline = DateTime.UtcNow + TestTimeouts.ToFinish(TimeSpan.FromSeconds(10));
            while (DateTime.UtcNow < termDeadline)
            {
                var found = await host.PersistenceStore.GetWorkflowInstance(startedId);
                if (found is { Status: WorkflowStatus.Terminated })
                {
                    terminated = found;
                    break;
                }
                await Task.Delay(200);
            }

            terminated.Should().NotBeNull();
            terminated!.Status.Should().Be(WorkflowStatus.Terminated);
        }
        finally
        {
            host.Stop();
        }
    }
}
