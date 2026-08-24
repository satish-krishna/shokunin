using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Shokunin.Modules.Definitions.Persistence.Mongo;

/// <summary>
/// The stored shape of a catalog entry, kept distinct from the domain record the same way
/// PgDefinitionStore's DefinitionRow is (ADR-0029). Element names are explicit rather than
/// driver-inferred: without them the domain type IS the persistence schema, and renaming a property
/// silently orphans every stored document instead of failing.
/// </summary>
/// <remarks>
/// The _id is a domain-minted composite string, "{definitionId}@{version}", never an ObjectId —
/// SK0007 fails the build on a member typed MongoDB.Bson.ObjectId, and identity here genuinely
/// belongs to the domain: a definition version's identity IS its id and its version.
/// </remarks>
public sealed class DefinitionDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("definitionId")]
    public string DefinitionId { get; set; } = string.Empty;

    [BsonElement("version")]
    public int Version { get; set; }

    [BsonElement("kind")]
    public string Kind { get; set; } = string.Empty;

    [BsonElement("text")]
    public string Text { get; set; } = string.Empty;

    [BsonElement("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [BsonElement("status")]
    public string Status { get; set; } = string.Empty;

    [BsonElement("createdUtc")]
    public DateTime CreatedUtc { get; set; }

    [BsonElement("createdBy")]
    public string? CreatedBy { get; set; }

    public static string KeyFor(string definitionId, int version) => $"{definitionId}@{version}";
}
