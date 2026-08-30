using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// EF implementation of <see cref="IEntityStore"/> (ADR-0018) over <see cref="StatechartDbContext"/>.
/// The <c>seq</c> optimistic-concurrency fence in <see cref="Save"/>/<see cref="SaveWithLog"/> is
/// enforced EXPLICITLY, via a single conditional <c>UPDATE ... WHERE Id = @id AND Seq = @seq</c>
/// (EF Core's <c>ExecuteUpdate</c>) rather than a
/// SELECT-then-compare-then-<c>SaveChanges()</c> sequence -- see this class's Task 10 remarks below
/// for why. It deliberately does NOT rely on EF's own <c>[ConcurrencyCheck]</c>/<c>xmin</c>
/// row-versioning: the contract test's stale-seq case must prove this store's own filter rejected the
/// stale write, not that Postgres happened to serialize two writes (the anti-fake-green gate this
/// whole design exists to close) -- the same reasoning <c>MongoEntityStore</c>'s filtered
/// <c>ReplaceOne</c> already documents.
/// </summary>
/// <remarks>
/// <b>Task 10 fix: the fence must be atomic at the SQL statement, not just checked in memory.</b>
/// The original implementation read the stored row (<c>FirstOrDefault</c>), compared
/// <c>stored.Seq</c> against <c>entity.Seq</c> in .NET, then mutated the tracked entity and called
/// <c>SaveChanges()</c> -- which EF turns into an <c>UPDATE ... WHERE Id = @id</c> keyed on the
/// PRIMARY KEY ONLY, with no <c>Seq</c> predicate. That check only ever caught a race that had
/// already resolved SEQUENTIALLY (one writer's commit lands, and only THEN does a second writer's own
/// fresh <c>SELECT</c> observe the advanced <c>Seq</c> and refuse). It did nothing for two writers
/// racing GENUINELY concurrently: both <c>SELECT</c>s can observe the same pre-write <c>Seq</c> before
/// either commits, both pass the in-memory check, and Postgres's row lock then just serializes two
/// UNCONDITIONAL updates -- a silent lost update / torn log (two log rows for one hop; a
/// <c>ConcurrentEventsSerializeTests</c> run against the original code reproduced exactly this: both
/// racing <c>TransitionWorkflow</c> instances completed instead of one Terminating). Moving the
/// comparison INTO the <c>WHERE</c> clause makes the whole check-and-write one atomic statement --
/// Postgres itself guarantees only one of two concurrent conditional updates against the same row can
/// match, exactly mirroring <c>MongoEntityStore</c>'s filtered <c>ReplaceOne</c>.
/// </remarks>
public sealed class EfEntityStore(StatechartDbContext db, IUniqueViolationClassifier uniqueViolations) : IEntityStore
{
    public EntityInstance? Load(string id)
    {
        var row = db.Entities.AsNoTracking().FirstOrDefault(e => e.Id == id);
        return row is null ? null : ToInstance(row);
    }

    public void Create(EntityInstance entity)
    {
        // The Any()-then-Add pre-check still maps a SEQUENTIAL duplicate cleanly (one insert commits,
        // then a later caller's Any() observes the row). A genuinely CONCURRENT duplicate — both callers
        // observe "no row" before either insert lands — slips past that check and surfaces as a unique
        // violation on SaveChanges; the classifier maps it to the same ConcurrencyException the
        // sequential path throws, matching MongoEntityStore.Create's own duplicate-key mapping.
        if (db.Entities.AsNoTracking().Any(e => e.Id == entity.Id))
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        }

        db.Entities.Add(ToRow(entity));
        try
        {
            db.SaveChanges();
        }
        catch (Exception ex) when (uniqueViolations.IsUniqueViolation(ex))
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        }
    }

    public void Save(EntityInstance entity)
    {
        // ONE conditional UPDATE -- the seq check and the write are the SAME atomic statement (see
        // this class's Task 10 remarks). A single ExecuteUpdate call needs no explicit transaction:
        // it is already the only write Postgres performs for this call.
        // DefinitionId/DefinitionVersion are deliberately absent from this update. The pin is written
        // once by Create and a transition must never rewrite it -- a pin a transition could change is
        // not a pin (ADR-0031, slice 2).
        var rows = db.Entities
            .Where(e => e.Id == entity.Id && e.Seq == entity.Seq)
            .ExecuteUpdate(s => s
                .SetProperty(e => e.EntityType, entity.EntityType)
                .SetProperty(e => e.State, entity.State)
                .SetProperty(e => e.Status, entity.Status)
                .SetProperty(e => e.Data, entity.Data)
                .SetProperty(e => e.Seq, entity.Seq + 1)
                .SetProperty(e => e.ClosedAt, entity.ClosedAt)
                .SetProperty(e => e.PendingEnterSeq, entity.PendingEnterSeq)
                .SetProperty(e => e.PendingEnterSince, entity.PendingEnterSince));

        if (rows == 0)
        {
            ThrowStaleOrMissing(entity.Id, entity.Seq);
        }
    }

    /// <summary>Distinguishes "no row matched because the entity does not exist" from "no row matched
    /// because Seq had already moved on" purely for a clearer exception message -- both cases throw
    /// the same <see cref="ConcurrencyException"/> type either way.</summary>
    private void ThrowStaleOrMissing(string id, long expectedSeq)
    {
        var exists = db.Entities.AsNoTracking().Any(e => e.Id == id);
        throw new ConcurrencyException(exists
            ? $"Stale write to '{id}': expected seq {expectedSeq}, but the stored seq has moved on."
            : $"Entity '{id}' does not exist.");
    }

    /// <summary>
    /// ONE conditional UPDATE that deliberately does NOT touch Seq -- see
    /// <see cref="IEntityStore.ClearPendingEnter"/> for why advancing it here would invalidate the
    /// escalation timer the caller just armed. The WHERE clause carries the seq predicate, so a mark
    /// belonging to a transition that overtook this one is left alone and a second call is a no-op.
    /// </summary>
    public void ClearPendingEnter(string id, long seq)
    {
        db.Entities
            .Where(e => e.Id == id && e.PendingEnterSeq == seq)
            .ExecuteUpdate(s => s
                .SetProperty(e => e.PendingEnterSeq, (long?)null)
                .SetProperty(e => e.PendingEnterSince, (DateTimeOffset?)null));
    }

    public void AppendLog(TransitionRecord record)
    {
        db.TransitionLog.Add(ToRow(record));
        db.SaveChanges();
    }

    private static TransitionLogRow ToRow(TransitionRecord record) => new()
    {
        Id = record.Id.Value,
        EntityId = record.EntityId,
        Seq = record.Seq,
        From = record.From,
        Event = record.Event,
        Guard = record.Guard,
        To = record.To,
        By = record.By,
        At = record.At
    };

    /// <summary>
    /// The entity update (the same atomic, conditional <c>ExecuteUpdate</c> fence as <see cref="Save"/>
    /// -- see this class's Task 10 remarks) and the log-row insert are wrapped in ONE explicit
    /// <see cref="DbContext.Database"/> transaction: <c>ExecuteUpdate</c> issues its own SQL
    /// immediately (it bypasses the change tracker, so it is not part of a later
    /// <see cref="DbContext.SaveChanges()"/> batch the way a tracked mutation would be), so an
    /// explicit transaction is what makes "the conditional update landed" and "the log row landed"
    /// one all-or-nothing commit. A stale/missing seq rolls the transaction back and throws before the
    /// log insert is ever attempted -- neither write lands.
    /// </summary>
    public void SaveWithLog(EntityInstance entity, TransitionRecord record)
    {
        using var tx = db.Database.BeginTransaction();

        // DefinitionId/DefinitionVersion are deliberately absent from this update. The pin is written
        // once by Create and a transition must never rewrite it -- a pin a transition could change is
        // not a pin (ADR-0031, slice 2).
        var rows = db.Entities
            .Where(e => e.Id == entity.Id && e.Seq == entity.Seq)
            .ExecuteUpdate(s => s
                .SetProperty(e => e.EntityType, entity.EntityType)
                .SetProperty(e => e.State, entity.State)
                .SetProperty(e => e.Status, entity.Status)
                .SetProperty(e => e.Data, entity.Data)
                .SetProperty(e => e.Seq, entity.Seq + 1)
                .SetProperty(e => e.ClosedAt, entity.ClosedAt)
                .SetProperty(e => e.PendingEnterSeq, entity.PendingEnterSeq)
                .SetProperty(e => e.PendingEnterSince, entity.PendingEnterSince));

        if (rows == 0)
        {
            tx.Rollback();
            ThrowStaleOrMissing(entity.Id, entity.Seq);
        }

        db.TransitionLog.Add(ToRow(record));

        db.SaveChanges();   // the log insert, inside the SAME transaction as the conditional update
        tx.Commit();
    }

    /// <summary>Ordered by <c>Seq</c> -- the domain-owned sequence, identical to
    /// <c>MongoEntityStore.Log</c>. It previously ordered by a store-assigned auto-increment column,
    /// which made one port return two different orders depending on the provider.</summary>
    public IReadOnlyList<TransitionRecord> Log(string id) =>
        db.TransitionLog.AsNoTracking()
            .Where(r => r.EntityId == id)
            .OrderBy(r => r.Seq)
            .Select(r => new TransitionRecord(
                new PseudoKey(r.Id), r.EntityId, r.Seq, r.From, r.Event, r.Guard, r.To, r.By, r.At))
            .ToList();

    private static EntityInstance ToInstance(EntityRow r) => new()
    {
        Id = r.Id,
        EntityType = r.EntityType,
        DefinitionId = r.DefinitionId,
        DefinitionVersion = r.DefinitionVersion,
        State = r.State,
        Status = r.Status,
        Data = r.Data,
        Seq = r.Seq,
        ClosedAt = r.ClosedAt,
        PendingEnterSeq = r.PendingEnterSeq,
        PendingEnterSince = r.PendingEnterSince,
        CreatedUtc = r.CreatedUtc
    };

    private static EntityRow ToRow(EntityInstance e) => new()
    {
        Id = e.Id,
        EntityType = e.EntityType,
        DefinitionId = e.DefinitionId,
        DefinitionVersion = e.DefinitionVersion,
        State = e.State,
        Status = e.Status,
        Data = e.Data,
        Seq = e.Seq,
        ClosedAt = e.ClosedAt,
        PendingEnterSeq = e.PendingEnterSeq,
        PendingEnterSince = e.PendingEnterSince,
        CreatedUtc = e.CreatedUtc
    };
}
