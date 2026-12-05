using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Compatibility facade delegating to <see cref="EntityFramework.EfModelDriftGate"/>.
/// </summary>
public static class EfModelDriftGate
{
    public static IReadOnlyList<MigrationOperation> PendingModelChanges(DbContext db) =>
        EntityFramework.EfModelDriftGate.PendingModelChanges(db);

    public static string Describe(IReadOnlyList<MigrationOperation> operations) =>
        EntityFramework.EfModelDriftGate.Describe(operations);
}
