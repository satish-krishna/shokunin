using System;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Sqlite;

/// <summary>
/// SQLite implementation of <see cref="IUniqueViolationClassifier"/>: a primary-key or unique-index
/// violation surfaces from EF Core as a <see cref="DbUpdateException"/> wrapping a
/// <see cref="SqliteException"/> with primary error code 19 (<c>SQLITE_CONSTRAINT</c>) and extended
/// error code 1555 (<c>SQLITE_CONSTRAINT_PRIMARYKEY</c>) or 2067 (<c>SQLITE_CONSTRAINT_UNIQUE</c>).
/// </summary>
public sealed class SqliteUniqueViolationClassifier : IUniqueViolationClassifier
{
    private const int SqliteConstraintErrorCode = 19;
    private const int SqliteConstraintPrimaryKey = 1555;
    private const int SqliteConstraintUnique = 2067;

    public bool IsUniqueViolation(Exception ex) =>
        ex is DbUpdateException
        {
            InnerException: SqliteException
            {
                SqliteErrorCode: SqliteConstraintErrorCode,
                SqliteExtendedErrorCode: SqliteConstraintPrimaryKey or SqliteConstraintUnique or SqliteConstraintErrorCode
            }
        };
}
