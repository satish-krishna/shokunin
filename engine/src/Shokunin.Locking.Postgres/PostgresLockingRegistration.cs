using Medallion.Threading;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Locking;
using Shokunin.Persistence.Abstractions;
using Shokunin.Statecharts.Locking;

namespace Shokunin.Locking.Postgres;

public static class PostgresLockingRegistration
{
    /// <summary>
    /// How often a connection HOLDING a lock runs a no-op keepalive query. DistributedLock disables
    /// keepalive by default (<see cref="System.Threading.Timeout.InfiniteTimeSpan"/>), which leaves
    /// such a connection completely idle -- and a Postgres advisory lock is session-scoped, so an
    /// idle-connection reaper that closes the session silently releases the lock while its handle is
    /// still undisposed.
    /// </summary>
    /// <remarks>
    /// Deliberately short, because it costs almost nothing where it does not matter and everything
    /// where it does. Locks in this system are normally held for well under a second -- one
    /// statechart dispatch, or one workflow-core instance execution -- so the keepalive never fires
    /// at all on the common path. It only starts firing for a lock held long enough to look idle to
    /// a reaper, which is exactly the case it exists to protect.
    /// </remarks>
    public static readonly TimeSpan KeepaliveCadence = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Wires the deployment's lock substrate to the SAME Postgres the data lives in (ADR-0021/0025):
    /// Postgres advisory locks via Medallion, backing the statechart per-entity <see cref="IEntityLock"/>.
    /// Task 6 extends this to also back workflow-core's host-level lock. Chosen at the composition root,
    /// never auto-discovered.
    /// </summary>
    public static IServiceCollection AddPostgresLocking(this IServiceCollection services, string connectionString)
    {
        services.EnsureSinglePersistenceProvider(PersistenceProviderNames.Postgres, typeof(IEntityLock));
        // Medallion multiplexes connections under the hood when given a connection string (its docs'
        // preferred mode). Singleton: the provider is thread-safe and stateless per acquisition.
        //
        // KeepaliveCadence is set because DistributedLock disables it by default, and that default is
        // wrong for this system. A Postgres advisory lock is SESSION-scoped -- it dies with the
        // connection that took it, and nothing in Postgres expires it -- while the statechart
        // per-entity lock is held across an entire RunWorkflowSync, on a connection multiplexing
        // shares with workflow-core's host locks. Left at the default, that connection issues no
        // traffic at all for the whole window, so any reaper that closes idle connections releases a
        // lock whose handle is still undisposed, silently. LockKeepaliveTests reads the holding
        // backend's pg_stat_activity.state_change to prove the traffic actually happens; with this
        // argument removed it is frozen to the microsecond.
        // Workflow-core's host lock keeps multiplexing ON. Its traffic is exactly what multiplexing
        // is designed for: zero-timeout try/release cycles at poll rate, one per instance per poll,
        // each held for microseconds. Sharing one connection across those is the optimization the
        // library exists to provide, and this provider serves that workload only.
        services.AddSingleton<IDistributedLockProvider>(
            _ => new PostgresDistributedSynchronizationProvider(
                connectionString, options => options.KeepaliveCadence(KeepaliveCadence)));

        // The statechart per-entity lock gets its OWN provider with multiplexing OFF, so it never
        // shares a Postgres session with the churn above. This is issue #26's fix and it is a
        // correctness requirement, not a tuning choice.
        //
        // A Postgres advisory lock is SESSION-scoped: it dies with the connection that took it, and
        // nothing in Postgres expires it. The entity lock is held for the whole of a
        // RunWorkflowSync -- both steps, the activity launch, any escalation arming -- while
        // workflow-core hammers the same provider at poll rate. Sharing a connection between those
        // two lifetimes means anything that resets or recycles it takes the long-held lock down with
        // it, silently, while its handle is still open. Issue #26's instrumented CI failure showed
        // exactly that: "advisory locks: NONE; probe: ACQUIRABLE (nothing holds it)" while a
        // transition sat parked inside EnterStateStep, which is inside the lock -- so a second
        // dispatch acquired it legitimately and advanced an entity the first was still working on.
        //
        // The cost is a dedicated connection per HELD entity lock, which is one per concurrent
        // dispatch. That is the price of the guarantee; the seq fence protects the write, but the
        // side-effecting half of ADR-0014's split step sits outside it by design.
        //
        // EntityLockConnectionIsolationTests asserts the structural property (the two locks occupy
        // different Postgres backends) rather than the symptom, because the symptom is a race that
        // reproduced roughly one CI run in four.
        services.AddSingleton<IEntityLock>(_ => new DistributedLockEntityLock(
            new PostgresDistributedSynchronizationProvider(connectionString, options =>
            {
                options.KeepaliveCadence(KeepaliveCadence);
                options.UseMultiplexing(false);
            })));
        services.AddSingleton<WorkflowCore.Interface.IDistributedLockProvider>(
            sp => new WorkflowCoreDistributedLockProvider(sp.GetRequiredService<Medallion.Threading.IDistributedLockProvider>()));
        return services;
    }
}
