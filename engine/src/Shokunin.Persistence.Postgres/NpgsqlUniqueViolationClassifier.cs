using System;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shokunin.Persistence.EntityFramework;

namespace Shokunin.Persistence.Postgres;

/// <summary>
/// Postgres/Npgsql implementation of <see cref="IUniqueViolationClassifier"/>: a unique-constraint
/// violation is SQLSTATE 23505, surfaced by EF Core as a <see cref="DbUpdateException"/> wrapping a
/// <see cref="PostgresException"/>. Kept in the Postgres adapter (which already references Npgsql), so
/// the provider-agnostic EF base never does (ADR-0021).
/// </summary>
public sealed class NpgsqlUniqueViolationClassifier : IUniqueViolationClassifier
{
    public bool IsUniqueViolation(Exception ex) =>
        ex is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };
}
