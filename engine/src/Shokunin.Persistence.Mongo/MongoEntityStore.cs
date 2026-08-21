using System;
using System.Collections.Generic;
using System.Linq;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.Mongo;

/// <summary>
/// Mongo implementation of <see cref="IEntityStore"/> (ADR-0018, ADR-0021) over an
/// <see cref="IMongoDatabase"/> -- the Mongo analog of <c>EfEntityStore</c>. Collections mirror the
/// EF adapter's tables: <c>entities</c> holds the lean entity projection, <c>transition_log</c> holds
/// the append-only audit trail.
/// </summary>
/// <remarks>
/// <para>
/// <b>The seq fence is EXPLICIT</b> -- <see cref="Save"/> issues a <see cref="IMongoCollection{TDocument}.ReplaceOne"/>
/// filtered on <c>_id == entity.Id AND Seq == entity.Seq</c>. If <c>MatchedCount == 0</c> (no document
/// matched -- either the id does not exist, or another writer already advanced <c>Seq</c> past what
/// this caller read), this throws <see cref="ConcurrencyException"/>. This deliberately does NOT lean
/// on any Mongo optimistic-concurrency plugin or on write ordering: the contract test's stale-seq case
/// must prove THIS store's own filter rejected the stale write and that the loser's write did not
/// land -- the same anti-fake-green rationale as <c>EfEntityStore</c> (see its remarks).
/// </para>
/// <para>
/// <b>The entity <see cref="EntityInstance.Data"/> <c>JObject</c> needs its own Mongo serialization.</b>
/// The <c>entities</c> collection is not a workflow-core member, so
/// <see cref="ScopedWorkflowDataSerialization.EnsureRegistered"/> (scoped only to
/// <c>WorkflowInstance.Data</c> / <c>Event.EventData</c> / <c>ExecutionPointer.EventData</c>, per
/// ADR-0006) does not cover it. This type's static constructor registers a <c>BsonClassMap</c> for
/// <see cref="EntityInstance"/> that serializes <c>Data</c> with <see cref="JObjectBsonSerializer"/>
/// directly -- <see cref="EntityInstance.Data"/> is declared <c>JObject</c> (not <c>object</c>), so
/// unlike <see cref="ScopedWorkflowDataSerialization"/>'s <c>WorkflowInstance.Data</c>/<c>Event.EventData</c>
/// amendments, no <c>SerializerBase&lt;object&gt;</c> adapter is needed here: <see cref="JObjectBsonSerializer"/>'s
/// <c>ValueType == typeof(JObject)</c> matches the member's declared type exactly.
/// </para>
/// <para>
/// Runs once, guarded by a static constructor (the CLR runs it exactly once, before the first access
/// to this type, per ECMA-335 <c>beforefieldinit</c>/explicit static constructor semantics) -- this
/// covers both the DI-registered path (<see cref="MongoPersistenceRegistration.AddMongoPersistence"/>)
/// and tests that construct <see cref="MongoEntityStore"/> directly against an <see cref="IMongoDatabase"/>,
/// without needing a separate <c>EnsureRegistered()</c> call site.
/// </para>
/// </remarks>
public sealed class MongoEntityStore : IEntityStore
{
    private readonly IMongoCollection<EntityInstance> _entities;
    private readonly IMongoCollection<TransitionRecord> _log;

    static MongoEntityStore()
    {
        if (!BsonClassMap.IsClassMapRegistered(typeof(EntityInstance)))
        {
            BsonClassMap.RegisterClassMap<EntityInstance>(cm =>
            {
                cm.AutoMap();
                cm.MapIdProperty(e => e.Id);
                cm.GetMemberMap(e => e.Data).SetSerializer(new JObjectBsonSerializer());
            });
        }

        if (!BsonClassMap.IsClassMapRegistered(typeof(TransitionRecord)))
        {
            BsonClassMap.RegisterClassMap<TransitionRecord>(cm =>
            {
                cm.AutoMap();
                // TransitionRecord has no id member of its own (the IEntityStore port needs none);
                // Mongo still stamps every inserted document with a server-generated ObjectId "_id"
                // that this immutable record's constructor-matching creator map cannot bind to, so
                // extra elements must be tolerated on read.
                cm.SetIgnoreExtraElements(true);
            });
        }
    }

    public MongoEntityStore(IMongoDatabase database)
    {
        _entities = database.GetCollection<EntityInstance>("entities");
        _log = database.GetCollection<TransitionRecord>("transition_log");
    }

    public EntityInstance? Load(string id) =>
        _entities.Find(Builders<EntityInstance>.Filter.Eq(e => e.Id, id)).FirstOrDefault();

    public void Create(EntityInstance entity)
    {
        try
        {
            _entities.InsertOne(entity);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        }
    }

    public void Save(EntityInstance entity)
    {
        var expectedSeq = entity.Seq;

        var filter = Builders<EntityInstance>.Filter.And(
            Builders<EntityInstance>.Filter.Eq(e => e.Id, entity.Id),
            Builders<EntityInstance>.Filter.Eq(e => e.Seq, expectedSeq));

        var replacement = new EntityInstance
        {
            Id = entity.Id,
            EntityType = entity.EntityType,
            State = entity.State,
            Status = entity.Status,
            Data = entity.Data,
            Seq = expectedSeq + 1,
            ClosedAt = entity.ClosedAt
        };

        var result = _entities.ReplaceOne(filter, replacement);

        if (result.MatchedCount == 0)
        {
            throw new ConcurrencyException(
                $"Stale write to '{entity.Id}': expected seq {expectedSeq} was not matched.");
        }
    }

    public void AppendLog(TransitionRecord record) => _log.InsertOne(record);

    /// <summary>
    /// The seq-fenced <see cref="ReplaceOne"/> and the log <see cref="InsertOne"/> run inside ONE
    /// multi-document <see cref="IClientSessionHandle"/> transaction -- EphemeralMongo/the shared
    /// <see cref="MongoFixture"/> mongod run a single-node REPLICA SET (see <c>MongoFixture</c>'s
    /// <c>UseSingleNodeReplicaSet</c>), so transactions are supported. A stale seq
    /// (<c>MatchedCount == 0</c>) aborts the transaction before the log insert is ever attempted and
    /// throws <see cref="ConcurrencyException"/> -- nothing is written. This deliberately reuses the
    /// same client the collections were built from (<c>_entities.Database.Client</c>) rather than
    /// requiring a separate session parameter -- the Mongo analog of <c>EfEntityStore.SaveWithLog</c>'s
    /// single <c>SaveChanges()</c> commit.
    /// </summary>
    public void SaveWithLog(EntityInstance entity, TransitionRecord record)
    {
        var expectedSeq = entity.Seq;

        var filter = Builders<EntityInstance>.Filter.And(
            Builders<EntityInstance>.Filter.Eq(e => e.Id, entity.Id),
            Builders<EntityInstance>.Filter.Eq(e => e.Seq, expectedSeq));

        var replacement = new EntityInstance
        {
            Id = entity.Id,
            EntityType = entity.EntityType,
            State = entity.State,
            Status = entity.Status,
            Data = entity.Data,
            Seq = expectedSeq + 1,
            ClosedAt = entity.ClosedAt
        };

        using var session = _entities.Database.Client.StartSession();
        session.StartTransaction();
        try
        {
            var result = _entities.ReplaceOne(session, filter, replacement);
            if (result.MatchedCount == 0)
            {
                session.AbortTransaction();
                throw new ConcurrencyException(
                    $"Stale write to '{entity.Id}': expected seq {expectedSeq} was not matched.");
            }

            _log.InsertOne(session, record);
            session.CommitTransaction();
        }
        catch (Exception) when (session.IsInTransaction)
        {
            // Any failure that leaves the transaction still open (including a stale-seq abort's own
            // ConcurrencyException already having been aborted above -- IsInTransaction is false by
            // then, so this filter does not double-abort) rolls back so nothing partial lands.
            session.AbortTransaction();
            throw;
        }
    }

    public IReadOnlyList<TransitionRecord> Log(string id) =>
        _log.Find(Builders<TransitionRecord>.Filter.Eq(r => r.EntityId, id))
            .SortBy(r => r.Seq)
            .ToList();
}
