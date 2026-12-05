using System;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Shokunin.Persistence.Mongo;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.Mongo.Tests;

/// <summary>
/// Mongo persistence schema guard (issue #55): verifies that every engine Mongo document type is
/// decoupled from the runtime domain types (<see cref="EntityInstance"/>, <see cref="TransitionRecord"/>),
/// declares explicit <see cref="BsonIdAttribute"/> / <see cref="BsonElementAttribute"/> names on
/// every public property, and serializes to the exact expected BSON element names so a domain or
/// property rename can never silently orphan stored Mongo documents.
/// </summary>
public sealed class MongoDocumentMappingTests
{
    [Theory]
    [InlineData(typeof(EntityDocument))]
    [InlineData(typeof(TransitionDocument))]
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
    public void EntityDocument_pins_exact_stored_BSON_element_names()
    {
        var doc = new EntityDocument
        {
            EntityId = "e-1",
            ParentId = "parent-1",
            EntityType = "feature",
            DefinitionId = "feature-def",
            DefinitionVersion = 2,
            CreatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            State = "build",
            Status = EntityStatus.InProgress,
            Data = new JsonObject { ["riskLevel"] = "high" },
            Seq = 3,
            ClosedAt = new DateTimeOffset(2026, 1, 2, 4, 5, 6, TimeSpan.Zero),
        };

        var bson = doc.ToBsonDocument();

        bson.Names.Should().BeEquivalentTo(new[]
        {
            "entityId",
            "parentId",
            "entityType",
            "definitionId",
            "definitionVersion",
            "createdAt",
            "state",
            "status",
            "data",
            "seq",
            "closedAt",
        });
    }

    [Fact]
    public void TransitionDocument_pins_exact_stored_BSON_element_names()
    {
        var doc = new TransitionDocument
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            EntityId = "e-1",
            Seq = 1,
            From = "plan",
            Event = "prd.approved",
            Guard = "data.riskLevel == 'high'",
            To = "build",
            By = "user:pm",
            At = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
        };

        var bson = doc.ToBsonDocument();

        bson.Names.Should().BeEquivalentTo(new[]
        {
            "_id",
            "entityId",
            "seq",
            "from",
            "event",
            "guard",
            "to",
            "by",
            "at",
        });
    }

    [Theory]
    [InlineData(typeof(MongoEntityStore))]
    [InlineData(typeof(MongoEntityQuery))]
    public void Mongo_stores_never_bind_IMongoCollection_directly_to_domain_types(Type storeType)
    {
        var collectionTypes = storeType
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(f => f.FieldType)
            .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IMongoCollection<>))
            .Select(t => t.GetGenericArguments()[0])
            .ToList();

        collectionTypes.Should().NotBeEmpty();
        collectionTypes.Should().NotContain(typeof(EntityInstance));
        collectionTypes.Should().NotContain(typeof(TransitionRecord));
    }
}
