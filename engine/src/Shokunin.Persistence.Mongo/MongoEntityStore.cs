using System;
using System.Collections.Generic;
using System.Linq;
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
/// filtered on <c>entityId == entity.Id AND seq == entity.Seq</c>. If <c>MatchedCount == 0</c> (no document
/// matched -- either the id does not exist, or another writer already advanced <c>Seq</c> past what
/// this caller read), this throws <see cref="ConcurrencyException"/>. This deliberately does NOT lean
/// on any Mongo optimistic-concurrency plugin or on write ordering: the contract test's stale-seq case
/// must prove THIS store's own filter rejected the stale write and that the loser's write did not
/// land -- the same anti-fake-green rationale as <c>EfEntityStore</c> (see its remarks).
/// </para>
/// <para>
/// <b>The domain types are not the persistence schema.</b> Every method translates between
/// <see cref="EntityInstance"/>/<see cref="TransitionRecord"/> and the store-owned
/// <see cref="EntityDocument"/>/<see cref="TransitionDocument"/> shapes, which carry explicit
/// <c>[BsonElement]</c> names (ADR-0029) -- the Mongo counterpart of the EF adapter's
/// <c>EntityRow</c>/<c>TransitionLogRow</c> translation. The <c>JsonObject</c> entity data's Mongo
/// serialization is declared on <see cref="EntityDocument.Data"/>; see that type's remarks for why
/// <see cref="ScopedWorkflowDataSerialization"/> does not cover the <c>entities</c> collection.
/// </para>
/// </remarks>
public sealed class MongoEntityStore : IEntityStore
{
    private readonly IMongoCollection<EntityDocument> _entities;
    private readonly IMongoCollection<TransitionDocument> _log;

    public MongoEntityStore(IMongoDatabase database)
    {
        _entities = database.GetCollection<EntityDocument>("entities");
        _log = database.GetCollection<TransitionDocument>("transition_log");
    }

    public EntityInstance? Load(string id)
    {
        var document = _entities.Find(Builders<EntityDocument>.Filter.Eq(e => e.EntityId, id)).FirstOrDefault();
        return document is null ? null : ToInstance(document);
    }

    public void Create(EntityInstance entity)
    {
        try
        {
            _entities.InsertOne(ToDocument(entity, entity.Seq));
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        }
    }

    public void Save(EntityInstance entity)
    {
        var expectedSeq = entity.Seq;
        var filter = SeqFence(entity.Id, expectedSeq);
        var storedParentId = LoadParentIdOrDefault(entity.Id, entity.ParentId);
        var replacement = ToDocument(entity, expectedSeq + 1, storedParentId);

        var result = _entities.ReplaceOne(filter, replacement);

        if (result.MatchedCount == 0)
        {
            throw new ConcurrencyException(
                $"Stale write to '{entity.Id}': expected seq {expectedSeq} was not matched.");
        }
    }

    public void AppendLog(TransitionRecord record) => _log.InsertOne(ToDocument(record));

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
        var filter = SeqFence(entity.Id, expectedSeq);
        var storedParentId = LoadParentIdOrDefault(entity.Id, entity.ParentId);
        var replacement = ToDocument(entity, expectedSeq + 1, storedParentId);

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

            _log.InsertOne(session, ToDocument(record));
            session.CommitTransaction();
        }
        catch (Exception) when (session.IsInTransaction)
        {
            // Any failure that leaves the transaction still open (including a stale-seq abort's own
            // ConcurrencyException already having been aborted above -- IsInTransaction is false by
            // then, so this filter does not double-abort) rolls back, so nothing partial lands.
            session.AbortTransaction();
            throw;
        }
    }

    public IReadOnlyList<TransitionRecord> Log(string id) =>
        _log.Find(Builders<TransitionDocument>.Filter.Eq(r => r.EntityId, id))
            .SortBy(r => r.Seq)
            .ToList()
            .Select(ToRecord)
            .ToList();

    /// <summary>The optimistic-concurrency fence itself: id AND the seq the caller read. Built here
    /// once so <see cref="Save"/> and <see cref="SaveWithLog"/> cannot drift apart.</summary>
    private static FilterDefinition<EntityDocument> SeqFence(string id, long expectedSeq) =>
        Builders<EntityDocument>.Filter.And(
            Builders<EntityDocument>.Filter.Eq(e => e.EntityId, id),
            Builders<EntityDocument>.Filter.Eq(e => e.Seq, expectedSeq));

    private string? LoadParentIdOrDefault(string id, string? fallback)
    {
        var existing = _entities
            .Find(Builders<EntityDocument>.Filter.Eq(e => e.EntityId, id))
            .Project(e => new { e.ParentId })
            .FirstOrDefault();
        return existing is null ? fallback : existing.ParentId;
    }

    private static EntityDocument ToDocument(EntityInstance e, long seq) => ToDocument(e, seq, e.ParentId);

    private static EntityDocument ToDocument(EntityInstance e, long seq, string? parentId) => new()
    {
        EntityId = e.Id,
        ParentId = parentId,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status,
        Data = e.Data,
        Seq = seq,
        ClosedAt = e.ClosedAt,
        CreatedUtc = e.CreatedUtc
    };

    private static EntityInstance ToInstance(EntityDocument d) => new()
    {
        Id = d.EntityId,
        ParentId = d.ParentId,
        EntityType = d.EntityType,
        DefinitionId = d.DefinitionId,
        DefinitionVersion = d.DefinitionVersion,
        State = d.State,
        Status = d.Status,
        Data = d.Data,
        Seq = d.Seq,
        ClosedAt = d.ClosedAt,
        CreatedUtc = d.CreatedUtc
    };

    private static TransitionDocument ToDocument(TransitionRecord r) => new()
    {
        Id = r.Id.Value,
        EntityId = r.EntityId,
        Seq = r.Seq,
        From = r.From,
        Event = r.Event,
        Guard = r.Guard,
        To = r.To,
        By = r.By,
        At = r.At
    };

    private static TransitionRecord ToRecord(TransitionDocument d) =>
        new(new PseudoKey(d.Id), d.EntityId, d.Seq, d.From, d.Event, d.Guard, d.To, d.By, d.At);
}
