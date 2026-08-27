using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shokunin.Statecharts.Locking;
using Xunit;
using Xunit.Abstractions;

namespace Shokunin.Locking.Postgres.Tests;

/// <summary>
/// Issue #26 hardening. A Postgres advisory lock is SESSION-scoped: it lives and dies with the
/// connection that took it, and nothing in Postgres expires it. So the only way to lose one while
/// its handle is undisposed is for that connection to go away -- and DistributedLock ships an option
/// for exactly that hazard, off by default.
/// </summary>
/// <remarks>
/// <para>
/// From <c>PostgresConnectionOptionsBuilder.KeepaliveCadence</c>'s own documentation: "Some Postgres
/// setups have automation in place which aggressively kills idle connections. To prevent this, this
/// option sets the cadence at which we run a no-op 'keepalive' query on a connection that is holding
/// a lock. [...] Defaults to <c>Timeout.InfiniteTimeSpan</c>, which disables keepalive."
/// </para>
/// <para>
/// <c>AddPostgresLocking</c> did not set it, so a connection holding the statechart per-entity lock
/// across a whole <c>RunWorkflowSync</c> issued no traffic whatsoever for that entire window, on a
/// session it shares with workflow-core's host locks through multiplexing. This asserts the
/// OBSERVABLE consequence rather than the configuration call: Postgres itself must show the holding
/// backend doing something while the lock is held. Reading it off <c>pg_stat_activity</c> keeps the
/// test independent of the library's keepalive SQL text.
/// </para>
/// <para>
/// This does NOT claim to fix #26. That failure's window is around two seconds, far too fast for an
/// idle-connection reaper, so keepalive is hardening on its own merits and not a diagnosis. #26
/// stays open until an instrumented CI failure identifies the fingerprint.
/// </para>
/// </remarks>
public class LockKeepaliveTests : IClassFixture<PostgresFixture>
{
    private const string Key = "feature:keepalive-probe";

    private readonly PostgresFixture _fixture;
    private readonly ITestOutputHelper _output;

    public LockKeepaliveTests(PostgresFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public async Task A_held_lock_keeps_its_own_connection_busy_instead_of_leaving_it_idle()
    {
        var services = new ServiceCollection().AddPostgresLocking(_fixture.ConnectionString);
        using var sp = services.BuildServiceProvider();
        var entityLock = sp.GetRequiredService<IEntityLock>();

        await using var held = await entityLock.Acquire(Key, TimeSpan.FromSeconds(10), default);

        var pid = await HoldingBackendPid();
        pid.Should().NotBeNull("the advisory lock must be visible in pg_locks while it is held");
        _output.WriteLine($"holding backend pid={pid}");

        var before = await LastStateChange(pid!.Value);

        // Longer than the configured cadence by enough margin that a single missed tick under load
        // does not fail this, but short enough that an UNSET cadence cannot accidentally pass.
        await Task.Delay(PostgresLockingRegistration.KeepaliveCadence * 3);

        var after = await LastStateChange(pid.Value);
        _output.WriteLine($"state_change before={before:O} after={after:O}");

        after.Should().BeAfter(before,
            "a connection holding an advisory lock must issue keepalive traffic; with keepalive "
            + "disabled it sits completely idle and an idle-connection reaper takes the lock with it");
    }

    /// <summary>The backend Postgres believes is holding our advisory lock, read from pg_locks.</summary>
    private async Task<int?> HoldingBackendPid()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT pid FROM pg_locks WHERE locktype = 'advisory' AND granted ORDER BY pid LIMIT 1", conn);
        return await cmd.ExecuteScalarAsync() as int?;
    }

    /// <summary>
    /// When that backend last changed state. A keepalive query moves the session idle -> active ->
    /// idle, which advances this; a session doing nothing at all leaves it frozen.
    /// </summary>
    private async Task<DateTime> LastStateChange(int pid)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT state_change FROM pg_stat_activity WHERE pid = @pid", conn);
        cmd.Parameters.AddWithValue("pid", pid);
        var value = await cmd.ExecuteScalarAsync();
        value.Should().NotBeNull($"backend {pid} must still be connected while the lock is held");
        return (DateTime)value!;
    }
}
