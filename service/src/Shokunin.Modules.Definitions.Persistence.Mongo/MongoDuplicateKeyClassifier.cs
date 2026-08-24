using System;
using System.Linq;
using MongoDB.Driver;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The Mongo counterpart to NpgsqlUniqueViolationClassifier: a duplicate-key rejection is server error
/// 11000, surfaced by the driver as MongoWriteException on a single insert and as
/// MongoBulkWriteException when the insert was batched. Both are matched, because a store that only
/// handles the single-insert shape silently stops retrying the moment a caller batches.
/// </summary>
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
