using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shokunin.Persistence.Abstractions;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Runs one context's migrations, stamping a baseline first when it meets a database created by the
/// pre-migrations EnsureCreated path (ADR-0029).
/// </summary>
/// <remarks>
/// <para>
/// Such a database has real tables and no history table. Per Microsoft's guidance, EnsureCreated
/// "bypasses Migrations to create the schema, which causes MigrateAsync to fail" -- it would try to
/// create tables that already exist. Writing the first migration's history row before migrating
/// makes the database indistinguishable from one that was created by migrations all along.
/// </para>
/// <para>
/// MigrateAsync is called with no surrounding transaction or ExecutionStrategy on purpose. From EF
/// Core 9 onward an outer transaction prevents the migration lock from being acquired and raises
/// MigrationsUserTransactionWarning; on EF 8 there is no lock to protect, and the caller serializes
/// initializers instead. Either way, wrapping this call is wrong.
/// </para>
/// </remarks>
public sealed class EfSchemaInitializer<TContext>(TContext db, string probeTable) : ISchemaInitializer
    where TContext : DbContext
{
    public async Task Initialize(CancellationToken ct)
    {
        var history = db.GetService<IHistoryRepository>();

        if (!await history.ExistsAsync(ct) && await ProbeTableExists(ct))
        {
            var baseline = db.Database.GetMigrations().First();
            var productVersion = typeof(DbContext).Assembly.GetName().Version!.ToString();

            await db.Database.ExecuteSqlRawAsync(history.GetCreateScript(), ct);
            await db.Database.ExecuteSqlRawAsync(
                history.GetInsertScript(new HistoryRow(baseline, productVersion)), ct);
        }

        await db.Database.MigrateAsync(ct);
    }

    /// <summary>Asks Postgres directly rather than through the model: to_regclass returns null for an
    /// unknown relation instead of throwing, so this is a question, not an exception handler. The
    /// column alias is required -- EF's scalar SqlQueryRaw binds the result by the name "Value".</summary>
    private Task<bool> ProbeTableExists(CancellationToken ct) =>
        db.Database
            .SqlQueryRaw<bool>($"SELECT to_regclass('public.\"{probeTable}\"') IS NOT NULL AS \"Value\"")
            .SingleAsync(ct);
}
