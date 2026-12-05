using System;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.EntityFramework;

/// <summary>
/// The shared EF store resource for the statechart runtime's <see cref="IEntityStore"/> (ADR-0018,
/// ADR-0021): an <c>entities</c> table holding the lean entity projection and an append-only
/// <c>transition_log</c> table holding the audit trail. Module persistence assemblies own their own
/// EF context against the same physical database (ADR-0029) rather than binding to this one.
/// </summary>
/// <remarks>
/// Test isolation (one fresh, empty set of tables per <c>NewStore()</c> call in the contract test
/// suite) is handled by <c>Shokunin.Persistence.Postgres.Tests</c>' <c>TestDb</c> helper pointing
/// each context at its own, uniquely-named Postgres DATABASE rather than by varying anything on
/// this type: <see cref="Database.EnsureCreated"/> only creates schema objects the first time a
/// given physical database is seen -- once a database exists, later calls against it are a no-op
/// even against an otherwise-empty schema -- so isolating by schema name alone (with one shared
/// database) would silently skip table creation for every store after the first.
/// </remarks>
public class StatechartDbContext(DbContextOptions<StatechartDbContext> options) : DbContext(options)
{
    public DbSet<EntityRow> Entities => Set<EntityRow>();
    public DbSet<TransitionLogRow> TransitionLog => Set<TransitionLogRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EntityRow>(b =>
        {
            b.ToTable("entities");
            b.HasKey(e => e.Id);
            // COLLATE "C" is byte order, and it is a CORRECTNESS requirement rather than a
            // performance one. Id is the keyset tiebreak. Postgres' default database collation is
            // locale-aware (punctuation-insensitive, with its own case-folding rules) while Mongo
            // sorts strings by binary byte order, so "A-b" and "Ab" order differently on the two
            // providers. A cursor walk over an order the two providers disagree about skips or
            // repeats rows on one of them. Declared as a COLUMN collation, not in ORDER BY: column
            // collation makes the INDEX byte-ordered so the keyset walk still rides it, where
            // collating only in ORDER BY produces an index the sort cannot use and a silent sort node.
            b.Property(e => e.Id).HasMaxLength(200).UseCollation("C").IsRequired();
            b.Property(e => e.ParentId).HasMaxLength(200).UseCollation("C");
            b.Property(e => e.EntityType).IsRequired();
            b.Property(e => e.DefinitionId).HasMaxLength(200).IsRequired();
            b.Property(e => e.DefinitionVersion).IsRequired();
            b.Property(e => e.State).IsRequired();
            b.Property(e => e.Data)
                .HasConversion(new JsonObjectValueConverter())
                .HasColumnType("text");

            b.Property(e => e.CreatedUtc).IsRequired();

            // Serves the default (CreatedUtc, Id) keyset walk. Deliberately ONE index, not one per
            // filter combination: a selective type filter walks this index in order and discards
            // non-matching rows, which is the accepted trade recorded in the slice's design under
            // "Known limits". Descending-then-ascending to match the default ORDER BY CreatedUtc DESC,
            // Id ASC: an all-ascending index cannot serve that ordering because a backward index scan
            // reverses every column, not just the first, so it would yield (DESC, DESC) instead.
            b.HasIndex(e => new { e.CreatedUtc, e.Id })
                .IsDescending(true, false)
                .HasDatabaseName("ix_entities_created_utc_id");

            // Serves both direct-child lookups (WHERE ParentId = @id) and index-only child rollups
            // (GROUP BY EntityType, State, Status WHERE ParentId = @id) without touching heap pages.
            b.HasIndex(e => new { e.ParentId, e.EntityType, e.State, e.Status })
                .HasDatabaseName("ix_entities_parent_rollup");
        });

        modelBuilder.Entity<TransitionLogRow>(b =>
        {
            b.ToTable("transition_log");
            b.HasKey(r => r.Id);
            // ValueGeneratedNever: the key is the domain-minted PseudoKey the caller already set, so
            // EF must persist it as given rather than let Postgres assign one.
            b.Property(r => r.Id).ValueGeneratedNever();
            b.Property(r => r.EntityId).IsRequired();
            b.Property(r => r.From).IsRequired();
            b.Property(r => r.Event).IsRequired();
            b.Property(r => r.To).IsRequired();
            b.HasIndex(r => new { r.EntityId, r.Seq });
        });
    }
}

/// <summary>
/// EF row shape for <see cref="EntityInstance"/>. Kept as a distinct mapped type (rather than
/// mapping <see cref="EntityInstance"/> itself) so the DbContext owns its own persistence shape
/// independently of the runtime port's DTO; <see cref="EfEntityStore"/> translates between the two.
/// </summary>
public class EntityRow
{
    public string Id { get; set; } = string.Empty;
    public string? ParentId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public string DefinitionId { get; set; } = string.Empty;
    public int DefinitionVersion { get; set; }
    public string State { get; set; } = string.Empty;
    public EntityStatus Status { get; set; }
    public JsonObject Data { get; set; } = new();
    public long Seq { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// EF row shape for one <see cref="TransitionRecord"/>. <see cref="Id"/> is the record's own
/// domain-minted <see cref="PseudoKey"/> value, stored as the primary key -- the store assigns no
/// identity of its own.
/// </summary>
public class TransitionLogRow
{
    public Guid Id { get; set; }
    public string EntityId { get; set; } = string.Empty;
    public long Seq { get; set; }
    public string From { get; set; } = string.Empty;
    public string Event { get; set; } = string.Empty;
    public string? Guard { get; set; }
    public string To { get; set; } = string.Empty;
    public string? By { get; set; }
    public DateTimeOffset At { get; set; }
}
