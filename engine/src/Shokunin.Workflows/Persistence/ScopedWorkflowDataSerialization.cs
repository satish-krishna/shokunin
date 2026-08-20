using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using Newtonsoft.Json.Linq;
using WorkflowCore.Models;
using WorkflowCore.Persistence.MongoDB.Services;

namespace Shokunin.Workflows.Persistence;

/// <summary>
/// Scopes <see cref="JObjectBsonSerializer"/> to THREE members ONLY -- <see cref="WorkflowInstance.Data"/>,
/// <see cref="Event.EventData"/>, and <see cref="ExecutionPointer.EventData"/> (three explicit member
/// amendments; see the "Also amends" and "A THIRD member" remarks below for why the latter two were
/// added), via a <c>BsonClassMap</c> member serializer per member. This class never touches the
/// process-wide <c>MongoDB.Bson.BsonDefaults.DynamicDocumentSerializer</c> default, so other Mongo
/// document shapes in this same process keep the driver's stock decoding behavior -- proved by
/// <c>Shokunin.Workflows.SerializationTests.ScopedSerializationTests.Other_mongo_documents_are_unaffected_by_the_scope</c>.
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
/// <c>Shokunin.Workflows.SerializationTests.ScopedSerializationTests.Other_mongo_documents_are_unaffected_by_the_scope</c>
/// for the proof.
/// </para>
///
/// <para>
/// <b>Also amends <c>WorkflowCore.Models.Event.EventData</c> the SAME way, for the SAME reason.</b>
/// Discovered by the kata-orchestration-spine's Task 4 publish-before-subscribe race test: the same
/// decompiled static constructor that maps <c>WorkflowInstance.Data</c> (above) also does
/// <c>x.MapProperty(y =&gt; y.EventData)</c> on <c>WorkflowCore.Models.Event</c> with NO custom
/// serializer -- so a JObject-typed <c>IWorkflowHost.PublishEvent(..., object eventData, ...)</c>
/// payload falls through to the driver-global <c>object</c> serializer, i.e. the very
/// <c>ObjectSerializer</c> this method widens below. Its allow-list predicate accepts
/// <c>WorkflowCore.*</c> types (for <c>ControlPersistenceData</c> et al.) but <c>Newtonsoft.Json.Linq.JObject</c>
/// is not one, so <c>MongoPersistenceProvider.CreateEvent</c> throws
/// <c>BsonSerializationException</c> the moment ANY caller publishes a JObject event payload against
/// Mongo -- not only under the race ordering; the same throw reproduces publishing AFTER a
/// subscriber exists too, since it is a write-path serialization gap, not a subscription-timing one.
/// Amended via the exact same in-place <c>BsonMemberMap.SetSerializer</c> mechanism as <c>Data</c>
/// (same walls, same <see cref="ObjectAsJObjectSerializer"/> adapter, since <c>EventData</c> is also
/// declared <c>object</c>) -- still a per-member scope, not a blast-radius widening: <c>Event</c>'s
/// other members (<c>EventName</c>/<c>EventKey</c>/<c>EventTime</c>/<c>IsProcessed</c>) and every
/// non-workflow-core Mongo document type in the process are untouched.
/// </para>
///
/// <para>
/// <b>A THIRD member needs the same amendment: <c>WorkflowCore.Models.ExecutionPointer.EventData</c>.</b>
/// Also discovered by the Task 4 race test, one layer deeper than <c>Event.EventData</c> above:
/// <c>EventConsumer.SeedSubscription</c> (workflow-core's own code, decompiled) does
/// <c>pointer.EventData = evt.EventData;</c> then persists the WHOLE <c>WorkflowInstance</c> --
/// so the SAME JObject payload that just got past the <c>Event.EventData</c> fix above immediately
/// hits the identical wall one hop later, via <c>WorkflowInstance.ExecutionPointers</c> (an
/// <c>ExecutionPointerCollection</c>) embedding it. UNLIKE <c>WorkflowInstance</c>/<c>Event</c>,
/// <c>ExecutionPointer</c> has NO explicit <c>BsonClassMap.RegisterClassMap&lt;ExecutionPointer&gt;</c>
/// call anywhere in <c>MongoPersistenceProvider</c>'s static constructor (confirmed by decompiling the
/// full body, not assumed) -- it is purely convention-auto-mapped the first time anything actually
/// serializes it. That means the "amend an existing map in place" trick above does not apply the same
/// way: there is no pre-existing map to amend, so this repo registers <c>ExecutionPointer</c>'s
/// <see cref="System.Type"/> map ITSELF, first, via a plain <c>RegisterClassMap</c> call with the
/// <c>EventData</c> member serializer set inline -- safe here specifically BECAUSE nothing else ever
/// registers it, so the double-registration trap documented above for <c>WorkflowInstance</c> does not
/// apply. <c>ExecutionPointer</c> also declares three OTHER <c>object</c>-typed members
/// (<c>PersistenceData</c>, <c>ContextItem</c>, <c>Outcome</c>) that this repo deliberately leaves
/// alone: no test has ever put a raw JObject in them (they hold workflow-core's own control-data
/// types, or plain strings for outcome routing), so amending them would be unproven blast-radius
/// widening, not a fix for anything observed -- see <see cref="EnsureExecutionPointerEventDataAmended"/>.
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
        // already called UseMongoDB() first; either way, by the time this line returns, both
        // WorkflowInstance's and Event's BsonClassMaps (mapping Data/EventData -> the stock
        // object serializer) are guaranteed to be registered and NOT yet frozen.
        RuntimeHelpers.RunClassConstructor(typeof(MongoPersistenceProvider).TypeHandle);

        AmendObjectMemberToJObject<WorkflowInstance>(nameof(WorkflowInstance.Data));
        AmendObjectMemberToJObject<Event>(nameof(Event.EventData));
        EnsureExecutionPointerEventDataAmended();
    }

    /// <summary>
    /// Registers (or, defensively, amends) <see cref="ExecutionPointer"/>'s <c>EventData</c> member
    /// to <see cref="ObjectAsJObjectSerializer"/> -- see this class's remarks for why
    /// <c>ExecutionPointer</c> needs a DIFFERENT registration path than
    /// <see cref="AmendObjectMemberToJObject{T}"/> (no pre-existing class map to amend; this repo
    /// registers it fresh, first, itself).
    /// </summary>
    private static void EnsureExecutionPointerEventDataAmended()
    {
        var existing = BsonClassMap.GetRegisteredClassMaps()
            .FirstOrDefault(cm => cm.ClassType == typeof(ExecutionPointer));

        if (existing is null)
        {
            // The common path: nothing -- not workflow-core's own MongoPersistenceProvider static
            // constructor, which never touches ExecutionPointer -- has registered a class map for it
            // yet, so this is free to register its own from scratch. No double-registration trap here
            // (unlike WorkflowInstance/Event above), because nobody else ever calls
            // RegisterClassMap<ExecutionPointer>.
            BsonClassMap.RegisterClassMap<ExecutionPointer>(cm =>
            {
                cm.AutoMap();
                cm.GetMemberMap(nameof(ExecutionPointer.EventData)).SetSerializer(new ObjectAsJObjectSerializer());
            });
            return;
        }

        // Defensive fallback: something else got to ExecutionPointer's class map first (a different
        // call order, or a future workflow-core version that registers it explicitly). Amend in place,
        // exactly like WorkflowInstance/Event above, rather than assuming this call is always first.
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

        memberMap.SetSerializer(new ObjectAsJObjectSerializer());
    }

    /// <summary>
    /// Amends the registered <c>BsonClassMap&lt;<typeparamref name="T"/>&gt;</c>'s
    /// <paramref name="memberName"/> member map in place to
    /// <see cref="ObjectAsJObjectSerializer"/> -- the same mechanism, in the same order, for whichever
    /// workflow-core stock type/member is passed in (currently <c>WorkflowInstance.Data</c> and
    /// <c>Event.EventData</c>; see this class's remarks for why each needs it and why the amend-in-place
    /// approach, not a fresh <c>RegisterClassMap</c> call, is required).
    /// </summary>
    private static void AmendObjectMemberToJObject<T>(string memberName)
    {
        var classMap = BsonClassMap.GetRegisteredClassMaps()
            .FirstOrDefault(cm => cm.ClassType == typeof(T));

        if (classMap is null)
        {
            throw new InvalidOperationException(
                $"WALL: WorkflowCore.Persistence.MongoDB.Services.MongoPersistenceProvider's static " +
                $"constructor did not register a BsonClassMap<{typeof(T).Name}> as expected. The " +
                "amend-in-place mechanism ScopedWorkflowDataSerialization relies on no longer matches " +
                "this version of the package -- see ScopedWorkflowDataSerialization's remarks for the " +
                "decompiled behavior this was built against.");
        }

        var memberMap = classMap.GetMemberMap(memberName);

        if (memberMap is null)
        {
            throw new InvalidOperationException(
                $"WALL: {typeof(T).Name}'s registered BsonClassMap has no member map for {memberName}. " +
                "The amend-in-place mechanism ScopedWorkflowDataSerialization relies on no longer " +
                "matches this version of the package.");
        }

        if (classMap.IsFrozen)
        {
            throw new InvalidOperationException(
                $"WALL: {typeof(T).Name}'s BsonClassMap was already frozen (something serialized a " +
                $"{typeof(T).Name} before ScopedWorkflowDataSerialization.EnsureRegistered() ran). " +
                "BsonMemberMap.SetSerializer throws once frozen -- call EnsureRegistered() before any " +
                "workflow host touches Mongo in this process.");
        }

        // Amend the EXISTING member map in place -- do NOT call RegisterClassMap<T> ourselves; see
        // this class's remarks for why that throws / poisons the provider type.
        memberMap.SetSerializer(new ObjectAsJObjectSerializer());
    }

    /// <summary>
    /// Adapts <see cref="JObjectBsonSerializer"/> (ValueType == JObject) to an <c>object</c>-declared
    /// member -- see this file's remarks for why <c>BsonMemberMap.SetSerializer</c> requires the exact
    /// match. Shared by all THREE amended members (<see cref="WorkflowInstance.Data"/>,
    /// <see cref="Event.EventData"/>, and <see cref="ExecutionPointer.EventData"/>); this repo's
    /// convention (ADR-0003) is that workflow data AND event payloads are always JObject, so all three
    /// members reject anything else the same way.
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
                    $"ScopedWorkflowDataSerialization only supports JObject-typed values for the members " +
                    $"it amends (WorkflowInstance.Data, Event.EventData, ExecutionPointer.EventData); " +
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
