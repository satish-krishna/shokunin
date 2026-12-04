using System;
using Microsoft.EntityFrameworkCore;

namespace Shokunin.Modules.Entities.Persistence.Postgres;

/// <summary>
/// The commands table's own EF context, against the SAME physical database every other context uses
/// (ADR-0021's one store for all data). Its own migrations and its own history table: two contexts
/// sharing one history table would each read the other's rows as its own and skip real migrations
/// (ADR-0029).
/// </summary>
public class CommandsDbContext(DbContextOptions<CommandsDbContext> options) : DbContext(options)
{
    public DbSet<CommandRow> Commands => Set<CommandRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CommandRow>(b =>
        {
            b.ToTable("commands");

            // The command id IS the idempotency arbiter. Postgres backs the primary key with a unique
            // index, so two concurrent first-uses of one id cannot both insert: one wins and the other
            // gets SQLSTATE 23505, which PgCommandStore maps to Conflict so the caller re-reads and
            // takes the replay path. Client-supplied, so no surrogate is minted (SK0007, ADR-0030).
            b.HasKey(r => r.CommandId);

            b.Property(r => r.CommandId).HasMaxLength(200).IsRequired();
            b.Property(r => r.EntityId).HasMaxLength(200).IsRequired();
            b.Property(r => r.EventType).HasMaxLength(200).IsRequired();
            b.Property(r => r.Fingerprint).HasMaxLength(64).IsRequired();
            b.Property(r => r.PreDispatchSeq).IsRequired();
            b.Property(r => r.Status).HasMaxLength(40).IsRequired();
            b.Property(r => r.Detail).HasMaxLength(2000);
            b.Property(r => r.CreatedUtc).IsRequired();
            b.Property(r => r.ClaimedUtc);
            b.Property(r => r.PayloadJson);
            b.Property(r => r.Actor).HasMaxLength(200);

            // Not a query optimization on today's point reads, and deliberately kept anyway: every
            // operational question about this table ("what did this entity get sent") is by entity id,
            // and Slice 4's query surface will ask it. Named explicitly so the migration and the Mongo
            // initializer declare the same thing.
            b.HasIndex(r => r.EntityId).HasDatabaseName("ix_commands_entity_id");
            b.HasIndex(r => new { r.Status, r.EntityId }).HasDatabaseName("ix_commands_status_entity_id");
        });
    }
}

/// <summary>
/// EF row shape for a command. A distinct mapped type rather than the domain record itself, so this
/// context owns its persistence shape independently of the port's DTO and a domain rename fails
/// loudly here instead of silently orphaning stored rows (ADR-0029). Status is stored as its enum
/// NAME, never its ordinal: an ordinal makes reordering the enum a silent data corruption.
/// </summary>
public class CommandRow
{
    public string CommandId { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public long PreDispatchSeq { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }

    /// <summary>When the current InFlight claim was taken, or null when the row has never been
    /// claimed. Internal to TryClaim/Resolve's arbitration -- not part of CommandRecord and never
    /// reaches the wire.</summary>
    public DateTime? ClaimedUtc { get; set; }

    /// <summary>Optional JSON object payload serialized as text so deferred commands can be drained later.</summary>
    public string? PayloadJson { get; set; }

    /// <summary>Optional actor attribution captured at submission time for deferred command draining.</summary>
    public string? Actor { get; set; }
}

/// <summary>Migration coordinates every call site must agree on. See StatechartSchema for why these
/// are constants rather than literals repeated at each call site.</summary>
public static class CommandsSchema
{
    public const string HistoryTable = "__ef_history_commands";
    public const string MigrationsAssembly = "Shokunin.Modules.Entities.Persistence.Postgres";
    public const string ProbeTable = "commands";
}
