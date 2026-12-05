using System;
using System.Collections.Generic;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Persistence.EntityFramework;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Sqlite.Tests;

public sealed class SqliteEntityQueryTests : EntityQueryContractTests, IDisposable
{
    private readonly List<SqliteTestDb> _dbs = [];

    protected override (IEntityStore Store, IEntityQuery Query) NewPair()
    {
        var db = new SqliteTestDb();
        _dbs.Add(db);
        var ctx = db.NewContext();
        return (new EfEntityStore(ctx, new SqliteUniqueViolationClassifier()), new EfEntityQuery(ctx));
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
