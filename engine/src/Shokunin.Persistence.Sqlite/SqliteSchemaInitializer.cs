using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Shokunin.Persistence.Abstractions;
using WorkflowCore.Persistence.EntityFramework.Interfaces;

namespace Shokunin.Persistence.Sqlite;

/// <summary>
/// Runs one SQLite EF Core context's migrations during host startup (ADR-0029).
/// </summary>
public sealed class SqliteSchemaInitializer<TContext>(TContext db) : ISchemaInitializer
    where TContext : DbContext
{
    public Task Initialize(CancellationToken ct) => db.Database.MigrateAsync(ct);
}

/// <summary>
/// Ensures WorkflowCore's SQLite schema exists in the shared SQLite database file.
/// </summary>
/// <remarks>
/// <c>WorkflowCore.Persistence.Sqlite</c> ships no EF Core migrations and relies on
/// <c>Database.EnsureCreated()</c>, which EF Core skips whenever the physical database already
/// contains any tables (such as Shokunin's own migrated <c>entities</c>, <c>definitions</c>, or
/// <c>commands</c> tables). Checking <c>sqlite_master</c> for WorkflowCore's <c>Workflow</c> table
/// and invoking <see cref="IRelationalDatabaseCreator.CreateTablesAsync"/> when absent creates
/// WorkflowCore's tables idempotently regardless of initialization order, and enables WAL journal
/// mode on the database file header before WorkflowCore starts polling.
/// </remarks>
public sealed class WorkflowCoreSqliteSchemaInitializer(IWorkflowDbContextFactory contextFactory) : ISchemaInitializer
{
    public async Task Initialize(CancellationToken ct)
    {
        using var db = contextFactory.Build();
        if (db.Database.GetMigrations().Any())
        {
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
            return;
        }

        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(ct).ConfigureAwait(false))
        {
            await creator.CreateAsync(ct).ConfigureAwait(false);
        }

        var tableCount = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'Workflow'")
            .SingleAsync(ct)
            .ConfigureAwait(false);

        if (tableCount == 0)
        {
            await creator.CreateTablesAsync(ct).ConfigureAwait(false);
        }

        await db.Database.ExecuteSqlRawAsync(
            $"PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = {SqliteConnectionHelper.DefaultBusyTimeoutMs};",
            ct).ConfigureAwait(false);
    }
}
