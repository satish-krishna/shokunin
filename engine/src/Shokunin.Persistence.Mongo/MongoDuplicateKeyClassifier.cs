using System;
using System.Linq;
using MongoDB.Driver;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// The Mongo counterpart to NpgsqlUniqueViolationClassifier: a duplicate-key rejection is server error
/// 11000, surfaced by the driver as MongoWriteException on a single insert and as
/// MongoBulkWriteException when the insert was batched. Both are matched, because a store that only
/// handles the single-insert shape silently stops retrying the moment a caller batches.
/// </summary>
/// <remarks>
/// Lives in the engine's Mongo persistence assembly, the symmetric home to NpgsqlUniqueViolationClassifier
/// in engine/src/Shokunin.Persistence.Postgres, rather than in either module's Mongo assembly. SK0008
/// governs module-to-module reach, not module-to-engine, so both module Mongo assemblies referencing
/// this one is not a violation -- see ADR-0033's Important 5 finding.
/// </remarks>
public static class MongoDuplicateKeyClassifier
{
    private const int DuplicateKey = 11000;

    public static bool IsDuplicateKey(Exception ex) => ex switch
    {
        MongoWriteException write => write.WriteError?.Code == DuplicateKey,
        MongoBulkWriteException bulk => bulk.WriteErrors.Any(e => e.Code == DuplicateKey),
        _ => false,
    };
}
