using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Sqlite;
using Shokunin.Persistence.Sqlite;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared CommandStoreContractTests suite against SqliteCommandStore on a real
/// SQLite database file.</summary>
public sealed class SqliteCommandStoreTests : CommandStoreContractTests, IDisposable
{
    private readonly List<SqliteCommandsDbContext> _contexts = [];
    private readonly List<string> _directories = [];
    private string? _currentConnectionString;

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }

        _contexts.Clear();
        SqliteConnection.ClearAllPools();

        foreach (var dir in _directories)
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        _directories.Clear();
    }

    protected override ICommandStore NewStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"shokunin_sqlite_cmd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _directories.Add(dir);
        _currentConnectionString = SqliteConnectionHelper.NormalizeConnectionString(Path.Combine(dir, "commands.db"));

        var db = NewContext(_currentConnectionString);
        return new SqliteCommandStore(db);
    }

    protected override ICommandStore NewStoreOnSameData() =>
        new SqliteCommandStore(
            NewContext(_currentConnectionString ?? throw new InvalidOperationException("Call NewStore() first.")));

    [Fact]
    public async Task Status_is_persisted_as_the_enum_name_not_its_ordinal()
    {
        var store = NewStore();
        await store.Create(
            new CommandRecord(
                "cmd-1", "E1", "prd.approved", "fingerprint-a", PreDispatchSeq: 3,
                CommandStatus.Pending, Detail: null, DateTime.UtcNow, ResolvedUtc: null),
            CancellationToken.None);
        await store.Resolve("cmd-1", CommandStatus.Applied, null, DateTime.UtcNow, CancellationToken.None);

        var db = NewContext(_currentConnectionString!);
        var raw = await db.Database.SqlQueryRaw<string>(
            "SELECT \"Status\" AS \"Value\" FROM commands WHERE \"CommandId\" = {0}", "cmd-1")
            .SingleAsync();

        raw.Should().Be(nameof(CommandStatus.Applied), "an ordinal write would store \"1\" here instead of the name");
    }

    private SqliteCommandsDbContext NewContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<SqliteCommandsDbContext>()
            .UseSqlite(connectionString, sqlite =>
            {
                sqlite.MigrationsAssembly(SqliteCommandsSchema.MigrationsAssembly);
                sqlite.MigrationsHistoryTable(SqliteCommandsSchema.HistoryTable);
            })
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
            .Options;

        var db = new SqliteCommandsDbContext(options);
        _contexts.Add(db);
        new SqliteSchemaInitializer<SqliteCommandsDbContext>(db)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
