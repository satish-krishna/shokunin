using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// EF implementation of <see cref="IEntityStore"/> (ADR-0018) over <see cref="StatechartDbContext"/>.
/// The <c>seq</c> optimistic-concurrency fence in <see cref="Save"/> is enforced EXPLICITLY -- read
/// the stored row's <c>Seq</c>, compare, throw on mismatch, else advance to <c>Seq+1</c> -- mirroring
/// <c>InMemoryEntityStore.Save</c> exactly. It deliberately does NOT rely on EF's own
/// <c>[ConcurrencyCheck]</c>/<c>xmin</c> row-versioning: the contract test's stale-seq case must
/// prove this store's own check throws, not that Postgres happened to serialize two writes
/// (the anti-fake-green gate this whole design exists to close).
/// </summary>
public sealed class EfEntityStore(StatechartDbContext db) : IEntityStore
{
    public EntityInstance? Load(string id)
    {
        var row = db.Entities.AsNoTracking().FirstOrDefault(e => e.Id == id);
        return row is null ? null : ToInstance(row);
    }

    public void Create(EntityInstance entity)
    {
        if (db.Entities.AsNoTracking().Any(e => e.Id == entity.Id))
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
        }
        db.Entities.Add(ToRow(entity));
        db.SaveChanges();
    }

    public void Save(EntityInstance entity)
    {
        var stored = db.Entities.FirstOrDefault(e => e.Id == entity.Id);
        if (stored is null)
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
        }
        if (stored.Seq != entity.Seq)
        {
            throw new ConcurrencyException(
                $"Stale write to '{entity.Id}': expected seq {stored.Seq}, got {entity.Seq}.");
        }

        stored.EntityType = entity.EntityType;
        stored.State = entity.State;
        stored.Status = entity.Status;
        stored.Data = entity.Data;
        stored.Seq = entity.Seq + 1;
        stored.ClosedAt = entity.ClosedAt;
        db.SaveChanges();
    }

    public void AppendLog(TransitionRecord record)
    {
        db.TransitionLog.Add(new TransitionLogRow
        {
            EntityId = record.EntityId,
            Seq = record.Seq,
            From = record.From,
            Event = record.Event,
            Guard = record.Guard,
            To = record.To,
            By = record.By,
            At = record.At
        });
        db.SaveChanges();
    }

    /// <summary>
    /// The entity update (with the same explicit <c>seq</c> fence as <see cref="Save"/>) and the
    /// log-row insert are staged on the SAME <see cref="DbContext"/> change tracker and committed
    /// with ONE <see cref="DbContext.SaveChanges()"/> call -- EF wraps a single <c>SaveChanges()</c>
    /// in one database transaction, so both writes land or neither does. A stale seq throws before
    /// anything is staged, so <c>SaveChanges()</c> is never even called on the loser's write.
    /// </summary>
    public void SaveWithLog(EntityInstance entity, TransitionRecord record)
    {
        var stored = db.Entities.FirstOrDefault(e => e.Id == entity.Id);
        if (stored is null)
        {
            throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
        }
        if (stored.Seq != entity.Seq)
        {
            throw new ConcurrencyException(
                $"Stale write to '{entity.Id}': expected seq {stored.Seq}, got {entity.Seq}.");
        }

        stored.EntityType = entity.EntityType;
        stored.State = entity.State;
        stored.Status = entity.Status;
        stored.Data = entity.Data;
        stored.Seq = entity.Seq + 1;
        stored.ClosedAt = entity.ClosedAt;

        db.TransitionLog.Add(new TransitionLogRow
        {
            EntityId = record.EntityId,
            Seq = record.Seq,
            From = record.From,
            Event = record.Event,
            Guard = record.Guard,
            To = record.To,
            By = record.By,
            At = record.At
        });

        db.SaveChanges();   // ONE commit: the entity update AND the log insert together
    }

    public IReadOnlyList<TransitionRecord> Log(string id) =>
        db.TransitionLog.AsNoTracking()
            .Where(r => r.EntityId == id)
            .OrderBy(r => r.RowId)
            .Select(r => new TransitionRecord(r.EntityId, r.Seq, r.From, r.Event, r.Guard, r.To, r.By, r.At))
            .ToList();

    private static EntityInstance ToInstance(EntityRow r) => new()
    {
        Id = r.Id,
        EntityType = r.EntityType,
        State = r.State,
        Status = r.Status,
        Data = r.Data,
        Seq = r.Seq,
        ClosedAt = r.ClosedAt
    };

    private static EntityRow ToRow(EntityInstance e) => new()
    {
        Id = e.Id,
        EntityType = e.EntityType,
        State = e.State,
        Status = e.Status,
        Data = e.Data,
        Seq = e.Seq,
        ClosedAt = e.ClosedAt
    };
}
