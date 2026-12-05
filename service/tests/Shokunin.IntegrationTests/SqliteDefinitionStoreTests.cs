using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Sqlite;
using Shokunin.Persistence.Sqlite;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared DefinitionStoreContractTests suite against SqliteDefinitionStore on a
/// real SQLite database file.</summary>
public sealed class SqliteDefinitionStoreTests : DefinitionStoreContractTests, IDisposable
{
    private readonly List<SqliteDefinitionsDbContext> _contexts = [];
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

    protected override IDefinitionStore NewStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"shokunin_sqlite_def_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _directories.Add(dir);
        _currentConnectionString = SqliteConnectionHelper.NormalizeConnectionString(Path.Combine(dir, "definitions.db"));

        var db = NewContext(_currentConnectionString);
        return new SqliteDefinitionStore(db, Races.For<SqliteDefinitionStore>());
    }

    protected override IDefinitionStore NewStoreOnSameData() =>
        new SqliteDefinitionStore(
            NewContext(_currentConnectionString ?? throw new InvalidOperationException("Call NewStore() first.")),
            Races.For<SqliteDefinitionStore>());

    [Fact]
    public async Task A_duplicate_id_and_version_is_rejected_by_the_store_and_classified_as_a_uniqueness_violation()
    {
        var store = NewStore();
        await store.Publish(
            new DefinitionDraft("ticket", DefinitionKind.Statechart, "{}", "user:pm"), CancellationToken.None);

        var db = NewContext(_currentConnectionString!);
        db.Definitions.Add(new SqliteDefinitionRow
        {
            Id = "ticket",
            Version = 1,
            Kind = DefinitionKind.Statechart.ToString(),
            Text = "{}",
            ContentHash = DefinitionContentHash.Of("{}"),
            Status = DefinitionStatus.Active.ToString(),
            CreatedUtc = DateTime.UtcNow,
            CreatedBy = "user:pm",
        });

        var thrown = await Record.ExceptionAsync(() => db.SaveChangesAsync(CancellationToken.None));

        thrown.Should().NotBeNull("a second row with the same (Id, Version) violates the composite primary key");
        new SqliteUniqueViolationClassifier().IsUniqueViolation(thrown!).Should()
            .BeTrue("this is the exact exception shape SqliteDefinitionStore.Publish's catch filter depends on");
    }

    private SqliteDefinitionsDbContext NewContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<SqliteDefinitionsDbContext>()
            .UseSqlite(connectionString, sqlite =>
            {
                sqlite.MigrationsAssembly(SqliteDefinitionsSchema.MigrationsAssembly);
                sqlite.MigrationsHistoryTable(SqliteDefinitionsSchema.HistoryTable);
            })
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
            .Options;

        var db = new SqliteDefinitionsDbContext(options);
        _contexts.Add(db);
        new SqliteSchemaInitializer<SqliteDefinitionsDbContext>(db)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
