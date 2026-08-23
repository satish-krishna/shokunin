using System.Threading;
using System.Threading.Tasks;

namespace Shokunin.Persistence.Abstractions;

/// <summary>
/// Makes one store ready to be written to: tables and indexes present and current. Implemented once
/// per provider adapter assembly, by the assembly that owns the data — the engine never declares a
/// module's schema, and a module never declares the engine's (ADR-0021, ADR-0029).
/// </summary>
/// <remarks>
/// Deliberately NOT shaped as "apply ordered migrations against a history table": that is an EF
/// concept, and forcing Mongo into it would mean inventing a migrations collection to satisfy an
/// abstraction rather than a need. An EF implementation satisfies this by calling MigrateAsync; a
/// Mongo implementation satisfies it by ensuring indexes, which is idempotent and serialized
/// server-side. Both are "make the store ready", which is the only thing the host needs to ask for.
/// </remarks>
public interface ISchemaInitializer
{
    Task Initialize(CancellationToken ct);
}
