using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Postgres;
using Shokunin.Persistence.Postgres;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Runs the shared CommandStoreContractTests suite against PgCommandStore on a real Postgres
/// container. Each NewStore() truncates the table on the class-shared container, so the facts never
/// see another fact's rows.</summary>
/// <remarks>Every context this class opens is owned by the class and disposed with it, matching
/// PostgresDefinitionStoreTests: xUnit builds a new instance per fact, so that is the tightest
/// lifetime available.</remarks>
public class PostgresCommandStoreTests : CommandStoreContractTests, IClassFixture<TriagePostgresFixture>, IDisposable
{
    private readonly TriagePostgresFixture _pg;
    private readonly List<CommandsDbContext> _contexts = new();

    public PostgresCommandStoreTests(TriagePostgresFixture pg) => _pg = pg;

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }

        _contexts.Clear();
        GC.SuppressFinalize(this);
    }

    protected override ICommandStore NewStore()
    {
        var db = NewContext();
        // Concatenated rather than interpolated: ProbeTable is a const, so this folds to a literal and
        // no EF raw-SQL analyzer has an interpolation to complain about.
        db.Database.ExecuteSqlRaw("TRUNCATE TABLE " + CommandsSchema.ProbeTable);
        return new PgCommandStore(db);
    }

    protected override ICommandStore NewStoreOnSameData() => new PgCommandStore(NewContext());

    /// <summary>
    /// The shared suite's Every_status_round_trips_by_name fact reads back through CommandStatus on
    /// both ends, so a store persisting the ordinal instead of the name would pass it identically.
    /// This fact reads the raw column value with a direct SQL query and would fail if PgCommandStore
    /// ever wrote ((int)status).ToString() instead of status.ToString().
    /// </summary>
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

        var db = NewContext();
        // Concatenated rather than interpolated, matching NewStore()'s truncate above: ProbeTable is a
        // const, so this folds to a literal and no EF raw-SQL analyzer has an interpolation to
        // complain about. {0} is SqlQueryRaw's own parameter placeholder, not string interpolation.
        // SqlQueryRaw<string> requires the result column to be named "Value".
        var raw = await db.Database.SqlQueryRaw<string>(
            "SELECT \"Status\" AS \"Value\" FROM " + CommandsSchema.ProbeTable + " WHERE \"CommandId\" = {0}", "cmd-1")
            .SingleAsync();

        raw.Should().Be(nameof(CommandStatus.Applied), "an ordinal write would store \"1\" here instead of the name");
    }

    private CommandsDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<CommandsDbContext>()
            .UseNpgsql(_pg.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(CommandsSchema.MigrationsAssembly);
                npgsql.MigrationsHistoryTable(CommandsSchema.HistoryTable);
            })
            .Options;
        var db = new CommandsDbContext(options);
        _contexts.Add(db);
        new EfSchemaInitializer<CommandsDbContext>(db, CommandsSchema.ProbeTable)
            .Initialize(CancellationToken.None).GetAwaiter().GetResult();
        return db;
    }
}
