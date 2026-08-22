using System;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// Classifies whether a persistence exception is a unique-constraint violation, so
/// <see cref="EfEntityStore.Create"/> can map a genuinely concurrent duplicate insert to
/// <see cref="Shokunin.Statecharts.Runtime.ConcurrencyException"/> for provider parity — without the
/// provider-agnostic EF base referencing any specific ADO.NET driver (ADR-0021). The concrete
/// provider (e.g. Npgsql) supplies the implementation at the composition root.
/// </summary>
public interface IUniqueViolationClassifier
{
    bool IsUniqueViolation(Exception ex);
}
