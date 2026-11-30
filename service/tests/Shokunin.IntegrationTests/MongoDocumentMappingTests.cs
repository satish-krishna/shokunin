using System;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.Mongo;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.Mongo;
using Shokunin.Modules.Workflows.Domain;
using Shokunin.Modules.Workflows.Persistence.Mongo;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Service-module Mongo persistence schema guard (issue #55): verifies that every module Mongo
/// document type (<see cref="DefinitionDocument"/>, <see cref="CommandDocument"/>,
/// <see cref="TriageDecisionDocument"/>) is decoupled from domain records, declares explicit
/// <see cref="BsonIdAttribute"/> / <see cref="BsonElementAttribute"/> names on every public
/// property, and serializes to the exact pinned BSON element names.
/// </summary>
public sealed class MongoDocumentMappingTests
{
    [Theory]
    [InlineData(typeof(DefinitionDocument))]
    [InlineData(typeof(CommandDocument))]
    [InlineData(typeof(TriageDecisionDocument))]
    public void Every_public_property_declares_an_explicit_BsonElement_or_BsonId(Type documentType)
    {
        var properties = documentType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        properties.Should().NotBeEmpty();

        foreach (var prop in properties)
        {
            var hasBsonId = prop.GetCustomAttribute<BsonIdAttribute>() is not null;
            var bsonElement = prop.GetCustomAttribute<BsonElementAttribute>();
            var hasExplicitElementName = bsonElement is not null && !string.IsNullOrWhiteSpace(bsonElement.ElementName);

            (hasBsonId || hasExplicitElementName).Should().BeTrue(
                $"{documentType.Name}.{prop.Name} must declare [BsonId] or a non-empty [BsonElement(\"...\")] " +
                "so a CLR property rename cannot silently change stored Mongo field names (issue #55)");
        }
    }

    [Fact]
    public void DefinitionDocument_pins_exact_stored_BSON_element_names()
    {
        var doc = new DefinitionDocument
        {
            Id = DefinitionDocument.KeyFor("feature", 1),
            DefinitionId = "feature",
            Version = 1,
            Kind = "Statechart",
            Text = "{}",
            ContentHash = "abc",
            Status = "Active",
            CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            CreatedBy = "user:pm",
        };

        doc.ToBsonDocument().Names.Should().BeEquivalentTo(new[]
        {
            "_id",
            "definitionId",
            "version",
            "kind",
            "text",
            "contentHash",
            "status",
            "createdUtc",
            "createdBy",
        });
    }

    [Fact]
    public void CommandDocument_pins_exact_stored_BSON_element_names()
    {
        var doc = new CommandDocument
        {
            Id = "cmd-1",
            EntityId = "e-1",
            EventType = "prd.approved",
            Fingerprint = "hash",
            PreDispatchSeq = 1,
            Status = "Applied",
            Detail = "ok",
            CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ResolvedUtc = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc),
            ClaimedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        };

        doc.ToBsonDocument().Names.Should().BeEquivalentTo(new[]
        {
            "_id",
            "entityId",
            "eventType",
            "fingerprint",
            "preDispatchSeq",
            "status",
            "detail",
            "createdUtc",
            "resolvedUtc",
            "claimedUtc",
        });
    }

    [Fact]
    public void TriageDecisionDocument_pins_exact_stored_BSON_element_names()
    {
        var doc = new TriageDecisionDocument
        {
            Id = "td-1",
            Severity = "high",
            RecommendedAction = "escalate",
            Decision = "would-escalate",
            CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        };

        doc.ToBsonDocument().Names.Should().BeEquivalentTo(new[]
        {
            "_id",
            "severity",
            "recommendedAction",
            "decision",
            "createdUtc",
        });
    }

    [Theory]
    [InlineData(typeof(MongoDefinitionStore))]
    [InlineData(typeof(MongoCommandStore))]
    [InlineData(typeof(MongoTriageDecisionStore))]
    public void Service_Mongo_stores_never_bind_IMongoCollection_directly_to_domain_types(Type storeType)
    {
        var collectionTypes = storeType
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(f => f.FieldType)
            .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IMongoCollection<>))
            .Select(t => t.GetGenericArguments()[0])
            .ToList();

        collectionTypes.Should().NotBeEmpty();
        collectionTypes.Should().NotContain(typeof(DefinitionRecord));
        collectionTypes.Should().NotContain(typeof(CommandRecord));
        collectionTypes.Should().NotContain(typeof(TriageDecision));
    }
}
