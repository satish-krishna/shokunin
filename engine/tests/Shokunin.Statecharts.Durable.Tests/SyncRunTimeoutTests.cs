using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json.Nodes;
using Shokunin.Statecharts.Durable;
using Shokunin.Statecharts.Locking;
using Shokunin.Statecharts.Runtime;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using Xunit;

namespace Shokunin.Statecharts.Durable.Tests;

/// <summary>
/// What <see cref="StatechartDispatcher"/> does when <c>RunWorkflowSync</c> returns a transition that
/// did NOT finish. Read from workflow-core 3.14.0's own source rather than inferred: see
/// <c>src/WorkflowCore/Services/SyncWorkflowRunner.cs</c> at tag <c>v3.14.0</c>.
/// </summary>
/// <remarks>
/// <para>
/// The dispatcher's timeout handling was written on the belief that a sync-run timeout throws. It does
/// not. <c>RunWorkflowSync</c>'s <c>timeOut</c> overload is nothing but
/// <c>new CancellationTokenSource(timeOut).Token</c>, and the runner's loop is
/// <c>while ((wf.Status == WorkflowStatus.Runnable) &amp;&amp; !token.IsCancellationRequested)</c>.
/// When the deadline passes, the loop condition simply goes false and the method returns <c>wf</c>
/// normally -- with <see cref="WorkflowStatus.Runnable"/> still on it.
/// </para>
/// <para>
/// That matters because of ADR-0014's split step. <c>WorkflowExecutor.Execute</c> snapshots the
/// pointers that are active when it is entered, so <c>ApplyTransitionStep</c> runs in one iteration
/// and <c>EnterStateStep</c> in the next, with the token evaluated in the gap between them. A deadline
/// landing in that gap returns a transition that has written the entity but never entered the state.
/// </para>
/// <para>
/// The dispatcher checked only for <see cref="WorkflowStatus.Terminated"/>, so such a run fell through
/// to the ordinary outcome read and reported whatever the half-finished instance data happened to say.
/// The caller was told the event was handled. This fact pins the opposite.
/// </para>
/// <para>
/// A test double rather than a real deadline on purpose: the production timeout is 30 seconds, and a
/// test that waits it out proves the same thing far more slowly and far less reliably. What is under
/// test is the dispatcher's handling of the value the runner returns, and the double returns exactly
/// what the real runner's source says it returns.
/// </para>
/// </remarks>
public class SyncRunTimeoutTests
{
    private const string EntityId = "f1";

    [Fact]
    public async Task A_transition_that_times_out_mid_run_is_not_reported_as_a_handled_event()
    {
        var store = new InMemoryEntityStore();
        store.Create(new EntityInstance
        {
            Id = EntityId,
            EntityType = "feature",
            DefinitionId = "feature",
            DefinitionVersion = 1,
            CreatedUtc = DateTime.UtcNow,
            State = "plan",
            Status = EntityStatus.WaitingOnHuman,
            Seq = 0,
        });

        var lease = new RecordingEntityLock();
        var dispatcher = BuildDispatcher(store, lease, new TimedOutSyncRunner());

        var outcome = await dispatcher.Dispatch(EntityId, new StateEvent("prd.approved", By: "user:a"));

        outcome.Should().Be(
            DispatchOutcome.Error,
            "a run that returned Runnable never finished the transition -- reporting anything else "
            + "tells the caller the event was handled when EnterStateStep has not run");
    }

    /// <summary>
    /// The half of the defect that outlives the call. A timed-out instance is left Runnable AND
    /// queued (<c>RunWorkflowSync</c> still calls <c>QueueWork(id, QueueType.Index)</c> on its way
    /// out), so the background host resumes it -- while this dispatch has already returned and its
    /// <c>await using</c> has released the per-entity lock. The remaining step then runs with no lock
    /// held, which is the shape issue #26 reports and issue #35 names directly.
    /// </summary>
    [Fact]
    public async Task A_transition_that_times_out_mid_run_releases_the_entity_lock_it_was_holding()
    {
        var store = new InMemoryEntityStore();
        store.Create(new EntityInstance
        {
            Id = EntityId,
            EntityType = "feature",
            DefinitionId = "feature",
            DefinitionVersion = 1,
            CreatedUtc = DateTime.UtcNow,
            State = "plan",
            Status = EntityStatus.WaitingOnHuman,
            Seq = 0,
        });

        var lease = new RecordingEntityLock();
        var dispatcher = BuildDispatcher(store, lease, new TimedOutSyncRunner());

        await dispatcher.Dispatch(EntityId, new StateEvent("prd.approved", By: "user:a"));

        lease.Released.Should().BeTrue(
            "this documents the residual rather than approving it: the lock IS released while the "
            + "instance is still Runnable and queued, so whatever the dispatcher reports, the "
            + "unfinished transition can still be resumed by the host outside the lock");
    }

    private static StatechartDispatcher BuildDispatcher(
        IEntityStore store, IEntityLock entityLock, ISyncWorkflowRunner runner)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        var provider = services.BuildServiceProvider();

        // The catalog is genuinely unreachable from Dispatch: the entity type comes off the ENTITY,
        // not off a compiled definition, precisely so no catalog round trip is needed. Only Create
        // touches it. Passing null here is honest about that rather than fabricating a fake whose
        // presence would imply the code path uses one.
        return new StatechartDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            catalog: null!,
            clock: () => DateTimeOffset.UtcNow,
            syncRunner: runner,
            entityLock: entityLock,
            logger: NullLogger<StatechartDispatcher>.Instance);
    }

    /// <summary>
    /// Returns exactly what workflow-core 3.14.0's <c>SyncWorkflowRunner</c> returns when its deadline
    /// passes mid-run: the instance, unthrown, still <see cref="WorkflowStatus.Runnable"/>, carrying
    /// the data written by the step that did complete.
    /// </summary>
    private sealed class TimedOutSyncRunner : ISyncWorkflowRunner
    {
        public Task<WorkflowInstance> RunWorkflowSync<TData>(
            string workflowId, int version, TData data, string reference, TimeSpan timeOut, bool persistSate = true)
            where TData : new() =>
            Task.FromResult(TimedOut(data));

        public Task<WorkflowInstance> RunWorkflowSync<TData>(
            string workflowId, int version, TData data, string reference, CancellationToken token, bool persistSate = true)
            where TData : new() =>
            Task.FromResult(TimedOut(data));

        /// <summary>
        /// The dangerous shape specifically. <c>ApplyTransitionStep</c> DID complete -- it wrote the
        /// entity and stamped its verdict onto the instance data, which is the same hand-off channel
        /// PostWriteSeq rides -- and the deadline then landed in the gap before
        /// <c>EnterStateStep</c>. So the data says "Transitioned" while the status says the run never
        /// finished. A dispatcher that reads only the data reports a fully handled event.
        /// </summary>
        private static WorkflowInstance TimedOut<TData>(TData data)
        {
            var seeded = data as JsonObject ?? new JsonObject();
            seeded["outcome"] = nameof(DispatchOutcome.Transitioned);
            seeded["postWriteSeq"] = 1;

            return new WorkflowInstance
            {
                Id = Guid.NewGuid().ToString(),
                Status = WorkflowStatus.Runnable,
                Data = seeded,
            };
        }
    }

    private sealed class RecordingEntityLock : IEntityLock
    {
        public bool Released { get; private set; }

        public Task<IEntityLockHandle> Acquire(string key, TimeSpan wait, CancellationToken ct) =>
            Task.FromResult<IEntityLockHandle>(new Handle(this));

        private sealed class Handle(RecordingEntityLock owner) : IEntityLockHandle
        {
            public ValueTask DisposeAsync()
            {
                owner.Released = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
