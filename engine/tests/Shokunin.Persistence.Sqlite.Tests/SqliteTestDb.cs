using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Sqlite.Tests;

internal sealed class SqliteTestDb : IDisposable
{
    private readonly List<StatechartDbContext> _contexts = [];
    private readonly string _directory;

    public SqliteTestDb()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"shokunin_sqlite_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        DatabasePath = Path.Combine(_directory, "shokunin.db");
        ConnectionString = SqliteConnectionHelper.NormalizeConnectionString(DatabasePath);
    }

    public string DatabasePath { get; }

    public string ConnectionString { get; }

    public StatechartDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<StatechartDbContext>()
            .UseSqlite(ConnectionString, sqlite =>
            {
                sqlite.MigrationsAssembly(SqliteStatechartSchema.MigrationsAssembly);
                sqlite.MigrationsHistoryTable(SqliteStatechartSchema.HistoryTable);
            })
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
            .Options;

        var db = new StatechartDbContext(options);
        _contexts.Add(db);
        new SqliteSchemaInitializer<StatechartDbContext>(db)
            .Initialize(CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        return db;
    }

    public void Dispose()
    {
        foreach (var ctx in _contexts)
        {
            ctx.Dispose();
        }

        _contexts.Clear();
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
