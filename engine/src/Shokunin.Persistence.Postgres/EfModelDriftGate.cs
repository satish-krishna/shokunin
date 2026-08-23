using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Answers "does this context's model differ from its own migration snapshot?" without a database, a
/// CLI, or an EF version bump (ADR-0029's model-drift gate).
/// </summary>
/// <remarks>
/// <para>
/// Column drift is self-reporting: EF names every mapped column in the SQL it emits, so a column with
/// no migration fails on the first query. Index, unique-constraint, check-constraint, default-value,
/// and max-length drift is not — EF emits no SQL naming any of them, so the model and the database
/// can disagree indefinitely while every test passes. That silent half is what a catalog arbitrating
/// concurrent writes with a unique index rests on, so it gets a gate.
/// </para>
/// <para>
/// The snapshot is a design-time model and must be finalized and runtime-initialized before it can be
/// compared: GetRelationalModel() on a raw snapshot model returns null, and the diff then reports the
/// entire schema as pending, which reads as a catastrophic failure and is really an uninitialized
/// model. The designTime:true argument is what keeps both sides on the same footing.
/// </para>
/// </remarks>
public static class EfModelDriftGate
{
    public static IReadOnlyList<MigrationOperation> PendingModelChanges(DbContext db)
    {
        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot
            ?? throw new InvalidOperationException(
                $"{db.GetType().Name} has no model snapshot. A context with no migrations cannot be "
                + "checked for drift; run 'dotnet ef migrations add' against its own provider assembly first.");

        var initializer = db.GetService<IModelRuntimeInitializer>();
        var snapshotModel = initializer.Initialize(
            ((IMutableModel)snapshot.Model).FinalizeModel(), designTime: true, validationLogger: null);

        var currentModel = db.GetService<IDesignTimeModel>().Model;

        return db.GetService<IMigrationsModelDiffer>()
            .GetDifferences(snapshotModel.GetRelationalModel(), currentModel.GetRelationalModel());
    }

    /// <summary>Turns a diff into an assertion message that names the operation types, so a failure
    /// reads "AlterColumnOperation, CreateIndexOperation" rather than "expected empty".</summary>
    public static string Describe(IReadOnlyList<MigrationOperation> operations) =>
        operations.Count == 0
            ? "the model matches its snapshot"
            : "the model has drifted from its migration snapshot. Run 'dotnet ef migrations add <Name> "
              + "--project <the owning provider assembly>'. Pending operations: "
              + string.Join(", ", operations.Select(o => o.GetType().Name));
}
