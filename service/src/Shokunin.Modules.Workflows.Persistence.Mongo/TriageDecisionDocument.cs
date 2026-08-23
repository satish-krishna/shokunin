using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Shokunin.Modules.Workflows.Persistence.Mongo;

/// <summary>
/// The stored shape of a triage decision, kept distinct from the domain DTO the same way
/// PgTriageDecisionStore's TriageDecisionRow is (ADR-0029). Element names are explicit rather than
/// driver-inferred: without them the domain class IS the persistence schema, and renaming a property
/// silently orphans every stored document instead of failing.
/// </summary>
public sealed class TriageDecisionDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonElement("severity")]
    public string Severity { get; set; } = string.Empty;

    [BsonElement("recommendedAction")]
    public string RecommendedAction { get; set; } = string.Empty;

    [BsonElement("decision")]
    public string Decision { get; set; } = string.Empty;

    [BsonElement("createdUtc")]
    public DateTime CreatedUtc { get; set; }
}
