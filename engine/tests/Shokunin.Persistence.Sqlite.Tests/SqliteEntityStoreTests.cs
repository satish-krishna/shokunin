using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using FluentAssertions;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Sqlite.Tests;

public sealed class SqliteEntityStoreTests : EntityStoreContractTests, IDisposable
{
    private readonly List<SqliteTestDb> _dbs = [];

    protected override IEntityStore NewStore()
    {
        var db = new SqliteTestDb();
        _dbs.Add(db);
        return new EfEntityStore(db.NewContext(), new SqliteUniqueViolationClassifier());
    }

    [Fact]
    public void Duplicate_primary_key_insert_is_classified_as_a_unique_violation()
    {
        using var testDb = new SqliteTestDb();
        var store = new EfEntityStore(testDb.NewContext(), new SqliteUniqueViolationClassifier());

        store.Create(new EntityInstance
        {
            Id = "dup-1",
            EntityType = "ticket",
            DefinitionId = "ticket",
            DefinitionVersion = 1,
            State = "open",
            Status = EntityStatus.InProgress,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        });

        using var secondCtx = testDb.NewContext();
        secondCtx.Entities.Add(new EntityRow
        {
            Id = "dup-1",
            EntityType = "ticket",
            DefinitionId = "ticket",
            DefinitionVersion = 1,
            State = "open",
            Status = EntityStatus.InProgress,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = DateTime.UtcNow,
        });

        var ex = Record.Exception(() => secondCtx.SaveChanges());
        ex.Should().NotBeNull();
        new SqliteUniqueViolationClassifier().IsUniqueViolation(ex!).Should().BeTrue();
    }

    public void Dispose()
    {
        foreach (var db in _dbs)
        {
            db.Dispose();
        }

        _dbs.Clear();
    }
}
