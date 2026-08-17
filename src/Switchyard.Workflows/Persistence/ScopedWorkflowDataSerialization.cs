using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using Newtonsoft.Json.Linq;
using WorkflowCore.Models;
using WorkflowCore.Persistence.MongoDB.Services;

namespace Switchyard.Workflows.Persistence;

/// <summary>
/// Scopes <see cref="JObjectBsonSerializer"/> to <see cref="WorkflowInstance.Data"/> ONLY, via a
/// <c>BsonClassMap</c> member serializer. This class never touches the process-wide
/// <c>MongoDB.Bson.BsonDefaults.DynamicDocumentSerializer</c> default, so other Mongo document
/// shapes in this same process keep the driver's stock decoding behavior -- proved by
/// <c>Switchyard.Workflows.SerializationTests.ScopedSerializationTests.Other_mongo_documents_are_unaffected_by_the_scope</c>.
///
/// <para>
/// <b>Also widens the driver's global <c>ObjectSerializer</c> allow-list, scoped to
/// <c>WorkflowCore.*</c> only.</b> <see cref="EnsureRegistered"/> registers
/// <c>new ObjectSerializer(type =&gt; ObjectSerializer.DefaultAllowedTypes(type) ||
/// (type.FullName?.StartsWith("WorkflowCore.") ?? false))</c> -- keeping the driver's own default
/// predicate (so arbitrary process types stay rejected, closing the BSON deserialization-gadget hole
/// the guard exists for) and additionally admitting only the <c>WorkflowCore.*</c> namespace, whose
/// stock control types (e.g. <c>WorkflowCore.Models.ControlPersistenceData</c>, persisted by every
/// multi-<c>Children</c> fan-out step such as <c>parallel</c>/<c>schedule</c>) the default filter
/// otherwise rejects outright, silently parking the pointer. This is NOT the same mechanism as the
/// <c>Data</c>-member scoping above (that one is a per-member serializer swap; this one is a
/// process-wide but namespace-narrowed <c>ObjectSerializer</c> replacement, the only shape the driver
/// exposes for this guard) -- see <see cref="EnsureRegistered"/> for the exact predicate and why it
/// must never widen further.
/// </para>
///
/// <para>
/// <b>THE CRUX -- confirmed by decompiling WorkflowCore.Persistence.MongoDB.dll
/// 3.14.0 directly (ilspycmd), not assumed:</b> <c>WorkflowCore.Persistence.MongoDB.Services.MongoPersistenceProvider</c>
/// has an explicit static constructor (so it is NOT <c>beforefieldinit</c> -- the CLR guarantees it
/// runs exactly once, immediately before the first access to any static member or the first
/// instance construction of that type, and not any earlier) that calls
/// <c>BsonClassMap.RegisterClassMap&lt;WorkflowInstance&gt;(x =&gt; { ...; x.MapProperty(y =&gt;
/// y.Data).SetSerializer(new DataObjectSerializer()); ... })</c> -- i.e. the stock provider maps
/// <c>Data</c> to its own <c>DataObjectSerializer</c> the first time anything touches
/// <c>MongoPersistenceProvider</c> (in practice, the moment <c>UseMongoDB()</c>'s DI factory
/// resolves <c>IPersistenceProvider</c> and calls <c>new MongoPersistenceProvider(...)</c>). This
/// package version is unmodified (3.14.0), so the same decompiled behavior applies here.
/// </para>
///
/// <para>
/// <b>Registering our OWN class map for WorkflowInstance FIRST is a trap, not a fix.</b>
/// <c>BsonClassMap.RegisterClassMap(BsonClassMap)</c> does a plain
/// <c>Dictionary&lt;Type, BsonClassMap&gt;.Add(classMap.ClassType, classMap)</c> -- unconditional, no
/// "already registered" check -- so it throws <c>ArgumentException</c> the second time ANY code
/// registers a class map for a type that already has one. If we pre-registered
/// <c>WorkflowInstance</c> ourselves before <c>MongoPersistenceProvider</c>'s static constructor
/// ran, that static constructor's own <c>RegisterClassMap&lt;WorkflowInstance&gt;</c> call would
/// throw -- and because it is inside an explicit static constructor, the CLR wraps that in a
/// <c>TypeInitializationException</c> and PERMANENTLY poisons the <c>MongoPersistenceProvider</c>
/// type for the rest of the process (every subsequent access rethrows the same cached exception, per
/// ECMA-335 semantics) -- taking EventSubscription/Event/ControlPersistenceData/etc.'s class maps
/// down with it, since they are registered later in the same constructor body and never run. That
/// would break every workflow in the process, not just Data. This registration therefore never calls
/// <c>BsonClassMap.RegisterClassMap&lt;WorkflowInstance&gt;</c> itself.
/// </para>
///
/// <para>
/// <b>The actual mechanism: force the provider's static constructor to run first (on our terms),
/// then AMEND the member serializer on the map it already registered, before anything freezes it.</b>
/// <c>RuntimeHelpers.RunClassConstructor(typeof(MongoPersistenceProvider).TypeHandle)</c> is a public
/// BCL API that runs a type's static constructor immediately if it has not run yet, and is a
/// documented no-op if it has already run (safe and idempotent regardless of call order relative to
/// <c>UseMongoDB()</c>/<c>AddWorkflow</c>). After that call returns, <c>WorkflowInstance</c>'s class
/// map is registered in <c>BsonClassMap</c>'s internal registry -- but NOT frozen: freezing only
/// happens lazily, inside <c>BsonClassMap.LookupClassMap</c>/<c>Freeze()</c>, the first time the map
/// is actually used to serialize/deserialize something. While unfrozen, <c>BsonClassMap.GetMemberMap(string)</c>
/// (a public, non-freezing lookup -- unlike <c>LookupClassMap</c>, which freezes as a side effect)
/// retrieves the existing <c>Data</c> member map, and <c>BsonMemberMap.SetSerializer</c> is legal on
/// it because <em>the member map's own <c>_frozen</c> flag</em> (separate from the class map's) is
/// only flipped inside <c>BsonClassMap.Freeze()</c> -- so as long as this method runs before any
/// workflow host actually touches Mongo, the swap is legal and takes effect for every later
/// read/write of <c>WorkflowInstance.Data</c>, and for that member ONLY.
/// </para>
///
/// <para>
/// <b>Why the assignment needs a wrapper, not <see cref="JObjectBsonSerializer"/> directly:</b>
/// <c>BsonMemberMap.SetSerializer</c> requires <c>serializer.ValueType == member's declared CLR
/// type</c> EXACTLY (throws <c>ArgumentException</c> otherwise, not merely assignability).
/// <c>WorkflowInstance.Data</c> is declared <c>object</c>; <c>JObjectBsonSerializer : SerializerBase&lt;JObject&gt;</c>
/// has <c>ValueType == typeof(JObject)</c>, which fails that exact-match check.
/// <see cref="ObjectAsJObjectSerializer"/> below is a thin <c>SerializerBase&lt;object&gt;</c>
/// adapter (ValueType == typeof(object), matching the member) that delegates to a
/// <see cref="JObjectBsonSerializer"/> instance -- mirroring how the stock <c>DataObjectSerializer</c>
/// it replaces is itself declared as <c>SerializerBase&lt;object&gt;</c> for the exact same reason.
/// </para>
///
/// <para>
/// Because this swap happens directly on the <c>Data</c> member map, both READ and WRITE for
/// <c>WorkflowInstance.Data</c> now go straight through <see cref="JObjectBsonSerializer"/>. No
/// discriminator/dynamic-document resolution is consulted at all for this one field, because an
/// explicit member serializer bypasses that resolution entirely.
/// <c>BsonDefaults.DynamicDocumentSerializer</c> is never touched by this class, so any OTHER Mongo
/// document type in the same process -- e.g. an unrelated collection with an <c>object</c>-typed
/// field -- keeps the driver's stock "decode as the driver default" behavior. See
/// <c>Switchyard.Workflows.SerializationTests.ScopedSerializationTests.Other_mongo_documents_are_unaffected_by_the_scope</c>
/// for the proof.
/// </para>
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

        // SECURITY-SCOPED WIDENING, not a blanket one -- WALL FOUND by Task 7's
        // ScheduleFanoutProofTests: MongoDB.Driver 2.19+'s ObjectSerializer defaults to a restrictive
        // AllowedTypes filter (a deserialization-gadget guard). Any WorkflowStep with >1 Children (the
        // Sequence-container fan-out both ParallelStrategy and the upcoming ScheduleStrategy use)
        // persists a WorkflowCore.Models.ControlPersistenceData -- a stock workflow-core type the
        // default filter rejects -- which silently parks the pointer forever. The fix widens the
        // allow-list to ALSO admit WorkflowCore.* types, on top of (never instead of) the driver's own
        // default predicate, so arbitrary process types remain rejected exactly as before. DO NOT
        // change this to ObjectSerializer.AllAllowedTypes or any predicate that returns true
        // unconditionally -- that disables the guard entirely and reopens the BSON
        // deserialization-gadget risk it exists to close. Guarded by the same one-time
        // Interlocked.Exchange latch as the JObject registration below, so this runs exactly once per
        // process regardless of how many hosts/tests call EnsureRegistered().
        BsonSerializer.RegisterSerializer(new ObjectSerializer(
            type => ObjectSerializer.DefaultAllowedTypes(type) || (type.FullName?.StartsWith("WorkflowCore.") ?? false)));

        // Force MongoPersistenceProvider's static constructor to run NOW, deterministically, before
        // any DI resolution or Mongo I/O happens in this process. No-op (per RunClassConstructor's
        // documented contract) if it already ran -- e.g. because some other code in this process
        // already called UseMongoDB() first; either way, by the time this line returns,
        // WorkflowInstance's BsonClassMap (mapping Data -> the stock DataObjectSerializer) is
        // guaranteed to be registered and NOT yet frozen.
        RuntimeHelpers.RunClassConstructor(typeof(MongoPersistenceProvider).TypeHandle);

        var classMap = BsonClassMap.GetRegisteredClassMaps()
            .FirstOrDefault(cm => cm.ClassType == typeof(WorkflowInstance));

        if (classMap is null)
        {
            throw new InvalidOperationException(
                "WALL: WorkflowCore.Persistence.MongoDB.Services.MongoPersistenceProvider's static " +
                "constructor did not register a BsonClassMap<WorkflowInstance> as expected. The " +
                "amend-in-place mechanism ScopedWorkflowDataSerialization relies on no longer matches " +
                "this version of the package -- see ScopedWorkflowDataSerialization's remarks for the " +
                "decompiled behavior this was built against.");
        }

        var dataMemberMap = classMap.GetMemberMap(nameof(WorkflowInstance.Data));

        if (dataMemberMap is null)
        {
            throw new InvalidOperationException(
                "WALL: WorkflowInstance's registered BsonClassMap has no member map for Data. The " +
                "amend-in-place mechanism ScopedWorkflowDataSerialization relies on no longer matches " +
                "this version of the package.");
        }

        if (classMap.IsFrozen)
        {
            throw new InvalidOperationException(
                "WALL: WorkflowInstance's BsonClassMap was already frozen (something serialized a " +
                "WorkflowInstance before ScopedWorkflowDataSerialization.EnsureRegistered() ran). " +
                "BsonMemberMap.SetSerializer throws once frozen -- call EnsureRegistered() before any " +
                "workflow host touches Mongo in this process.");
        }

        // Amend the EXISTING member map in place -- do NOT call RegisterClassMap<WorkflowInstance>
        // ourselves; see this class's remarks for why that throws / poisons the provider type.
        dataMemberMap.SetSerializer(new ObjectAsJObjectSerializer());
    }

    /// <summary>
    /// Adapts <see cref="JObjectBsonSerializer"/> (ValueType == JObject) to
    /// <see cref="WorkflowInstance.Data"/>'s declared CLR type (object) -- see this file's remarks
    /// for why <c>BsonMemberMap.SetSerializer</c> requires the exact match.
    /// </summary>
    private sealed class ObjectAsJObjectSerializer : SerializerBase<object>
    {
        private readonly JObjectBsonSerializer _inner = new();

        public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, object value)
        {
            if (value is null)
            {
                context.Writer.WriteNull();
                return;
            }

            if (value is not JObject jObject)
            {
                throw new NotSupportedException(
                    $"ScopedWorkflowDataSerialization only supports JObject-typed WorkflowInstance.Data; " +
                    $"got {value.GetType()}.");
            }

            _inner.Serialize(context, args, jObject);
        }

        public override object Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
        {
            return _inner.Deserialize(context, args)!;
        }
    }
}
