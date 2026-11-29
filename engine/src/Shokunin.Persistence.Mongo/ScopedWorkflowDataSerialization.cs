using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using WorkflowCore.Models;
using WorkflowCore.Persistence.MongoDB.Services;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Scopes <see cref="JsonObjectBsonSerializer"/> to THREE members ONLY --
/// <see cref="WorkflowInstance.Data"/>, <see cref="Event.EventData"/>, and
/// <see cref="ExecutionPointer.EventData"/> -- via a <c>BsonClassMap</c> member serializer per
/// member. Never touches the process-wide <c>MongoDB.Bson.BsonDefaults.DynamicDocumentSerializer</c>
/// default, so unrelated Mongo document shapes in this same process keep the driver's stock
/// decoding behavior (proved by
/// <c>ScopedSerializationTests.Other_mongo_documents_are_unaffected_by_the_scope</c>).
/// </summary>
public static class ScopedWorkflowDataSerialization
{
    private static int _registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0)
        {
            return;
        }

        // Security-scoped allow-list widening: keeps MongoDB.Driver's DefaultAllowedTypes and
        // additionally admits WorkflowCore.* control types (e.g. ControlPersistenceData).
        BsonSerializer.RegisterSerializer(new ObjectSerializer(
            type => ObjectSerializer.DefaultAllowedTypes(type) || (type.FullName?.StartsWith("WorkflowCore.") ?? false)));

        // Force MongoPersistenceProvider's static constructor to run deterministically so
        // WorkflowInstance and Event class maps are registered and not yet frozen before we amend them.
        RuntimeHelpers.RunClassConstructor(typeof(MongoPersistenceProvider).TypeHandle);

        AmendObjectMemberToJsonObject<WorkflowInstance>(nameof(WorkflowInstance.Data));
        AmendObjectMemberToJsonObject<Event>(nameof(Event.EventData));
        EnsureExecutionPointerEventDataAmended();
    }

    private static void EnsureExecutionPointerEventDataAmended()
    {
        var existing = BsonClassMap.GetRegisteredClassMaps()
            .FirstOrDefault(cm => cm.ClassType == typeof(ExecutionPointer));

        if (existing is null)
        {
            BsonClassMap.RegisterClassMap<ExecutionPointer>(cm =>
            {
                cm.AutoMap();
                cm.GetMemberMap(nameof(ExecutionPointer.EventData)).SetSerializer(new ObjectAsJsonObjectSerializer());
            });
            return;
        }

        if (existing.IsFrozen)
        {
            throw new InvalidOperationException(
                "WALL: ExecutionPointer's BsonClassMap was already frozen before " +
                "ScopedWorkflowDataSerialization.EnsureRegistered() could amend its EventData member. " +
                "BsonMemberMap.SetSerializer throws once frozen -- call EnsureRegistered() before any " +
                "workflow host touches Mongo in this process.");
        }

        var memberMap = existing.GetMemberMap(nameof(ExecutionPointer.EventData))
            ?? throw new InvalidOperationException(
                "WALL: ExecutionPointer's registered BsonClassMap has no member map for EventData. " +
                "The amend-in-place mechanism ScopedWorkflowDataSerialization relies on no longer " +
                "matches this version of the package.");

        memberMap.SetSerializer(new ObjectAsJsonObjectSerializer());
    }

    private static void AmendObjectMemberToJsonObject<T>(string memberName)
    {
        var classMap = BsonClassMap.GetRegisteredClassMaps()
            .FirstOrDefault(cm => cm.ClassType == typeof(T));

        if (classMap is null)
        {
            throw new InvalidOperationException(
                $"WALL: WorkflowCore.Persistence.MongoDB.Services.MongoPersistenceProvider's static " +
                $"constructor did not register a BsonClassMap<{typeof(T).Name}> as expected.");
        }

        var memberMap = classMap.GetMemberMap(memberName)
            ?? throw new InvalidOperationException(
                $"WALL: {typeof(T).Name}'s registered BsonClassMap has no member map for {memberName}.");

        if (classMap.IsFrozen)
        {
            throw new InvalidOperationException(
                $"WALL: {typeof(T).Name}'s BsonClassMap was already frozen (something serialized a " +
                $"{typeof(T).Name} before ScopedWorkflowDataSerialization.EnsureRegistered() ran).");
        }

        memberMap.SetSerializer(new ObjectAsJsonObjectSerializer());
    }

    /// <summary>
    /// Adapts <see cref="JsonObjectBsonSerializer"/> (<c>ValueType == JsonObject</c>) to an
    /// <c>object</c>-declared member, matching <c>BsonMemberMap.SetSerializer</c>'s exact-type
    /// requirement.
    /// </summary>
    private sealed class ObjectAsJsonObjectSerializer : SerializerBase<object>
    {
        private readonly JsonObjectBsonSerializer _inner = new();

        public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, object value)
        {
            if (value is null)
            {
                context.Writer.WriteNull();
                return;
            }

            if (value is not JsonObject jsonObject)
            {
                throw new NotSupportedException(
                    $"ScopedWorkflowDataSerialization only supports JsonObject-typed values for the members " +
                    $"it amends (WorkflowInstance.Data, Event.EventData, ExecutionPointer.EventData); " +
                    $"got {value.GetType()}.");
            }

            _inner.Serialize(context, args, jsonObject);
        }

        public override object Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
        {
            return _inner.Deserialize(context, args)!;
        }
    }
}
