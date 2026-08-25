using System;
using System.Collections.Generic;
using System.Threading;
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
