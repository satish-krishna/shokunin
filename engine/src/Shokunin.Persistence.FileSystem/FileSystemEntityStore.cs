using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// Folder-backed <see cref="IEntityStore"/> storing one pretty-printed JSON file per entity at
/// <c>&lt;rootDirectory&gt;/&lt;entityId&gt;.json</c>, designed for repositories checked into Git.
/// </summary>
/// <remarks>
/// Each file carries both the <see cref="EntityInstance"/> snapshot and its append-only
/// <see cref="TransitionRecord"/> log so <see cref="SaveWithLog"/> commits both in one atomic
/// temp-file-and-rename operation. Passing a <see cref="PseudoKey"/> string as
/// <see cref="EntityInstance.Id"/> naturally names each file <c>&lt;pseudoKey&gt;.json</c>.
/// </remarks>
public sealed class FileSystemEntityStore : IEntityStore
{
    private readonly object _indexLock = new();
    private readonly Dictionary<string, EntityIndexEntry> _indexById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _childrenByParent = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rootIds = new(StringComparer.Ordinal);
    private bool _indexLoaded;

    public FileSystemEntityStore(string rootDirectory)
    {
        RootDirectory = FileSystemPathGuard.NormalizeRoot(rootDirectory);
    }

    public string RootDirectory { get; }

    public EntityInstance? Load(string id)
    {
        var path = FileSystemPathGuard.ResolveEntityFile(RootDirectory, id);
        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var envelope = ReadEnvelopeOrNull(path);
            return envelope?.Entity?.ToInstance();
        }
    }

    public void Create(EntityInstance entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var path = FileSystemPathGuard.ResolveEntityFile(RootDirectory, entity.Id);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var existing = ReadEnvelopeOrNull(path);
            if (existing?.Entity is not null)
            {
                throw new ConcurrencyException($"Entity '{entity.Id}' already exists.");
            }

            var record = EntityFileRecord.From(entity, entity.Seq);
            var envelope = new EntityFileEnvelope
            {
                Entity = record,
                Log = existing?.Log ?? [],
            };

            WriteEnvelope(path, envelope);
            UpsertIndexEntry(record);
        }
    }

    public void Save(EntityInstance entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        SaveCore(entity, record: null);
    }

    public void SaveWithLog(EntityInstance entity, TransitionRecord record)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(record);
        SaveCore(entity, record);
    }

    public void AppendLog(TransitionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var path = FileSystemPathGuard.ResolveEntityFile(RootDirectory, record.EntityId);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var envelope = ReadEnvelopeOrNull(path) ?? new EntityFileEnvelope();
            envelope.Log.Add(TransitionFileRecord.FromDomain(record));
            WriteEnvelope(path, envelope);
        }
    }

    public IReadOnlyList<TransitionRecord> Log(string id)
    {
        var path = FileSystemPathGuard.ResolveEntityFile(RootDirectory, id);
        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var envelope = ReadEnvelopeOrNull(path);
            if (envelope is null || envelope.Log.Count == 0)
            {
                return [];
            }

            return envelope.Log
                .Select(r => r.ToDomain())
                .OrderBy(r => r.Seq)
                .ToList();
        }
    }

    /// <summary>
    /// Invalidates the in-memory parent/children index so the next indexed read rebuilds it from
    /// disk. Useful when external tools (such as Git checkout/pull) modify files beneath
    /// <see cref="RootDirectory"/> while the process is running.
    /// </summary>
    public void RefreshIndex()
    {
        lock (_indexLock)
        {
            _indexById.Clear();
            _childrenByParent.Clear();
            _rootIds.Clear();
            _indexLoaded = false;
        }
    }

    /// <summary>
    /// Computes a live <see cref="ChildSummary"/> for <paramref name="parentId"/> directly from
    /// the in-memory secondary index with zero disk I/O after initial index load.
    /// </summary>
    internal ChildSummary SummarizeChildren(string parentId)
    {
        EnsureIndexLoaded();

        lock (_indexLock)
        {
            if (!_childrenByParent.TryGetValue(parentId, out var childIds) || childIds.Count == 0)
            {
                return ChildSummary.Empty;
            }

            var counts = new Dictionary<(string EntityType, string State, EntityStatus Status), int>();
            foreach (var childId in childIds)
            {
                if (!_indexById.TryGetValue(childId, out var entry))
                {
                    continue;
                }

                var key = (entry.EntityType, entry.State, entry.Status);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }

            return ChildSummary.FromBuckets(counts.Select(kvp =>
                new ChildSummaryBucket(kvp.Key.EntityType, kvp.Key.State, kvp.Key.Status, kvp.Value)));
        }
    }

    /// <summary>
    /// Returns all distinct parent entity ids currently indexed in memory, with zero disk I/O after
    /// initial index load.
    /// </summary>
    internal IReadOnlyList<string> ListParentIds()
    {
        EnsureIndexLoaded();

        lock (_indexLock)
        {
            return _childrenByParent
                .Where(kvp => kvp.Value.Count > 0)
                .Select(kvp => kvp.Key)
                .ToList();
        }
    }

    /// <summary>
    /// Reads only the files belonging to direct children of <paramref name="parentId"/> using the
    /// in-memory parent index, avoiding a full directory scan.
    /// </summary>
    internal IReadOnlyList<EntityInstance> SnapshotForParent(string parentId)
    {
        EnsureIndexLoaded();

        string[] childIds;
        lock (_indexLock)
        {
            if (!_childrenByParent.TryGetValue(parentId, out var set) || set.Count == 0)
            {
                return [];
            }

            childIds = set.ToArray();
        }

        return LoadMany(childIds);
    }

    /// <summary>
    /// Reads only the files belonging to root entities (<c>ParentId == null</c>) using the
    /// in-memory index, avoiding loading child entity files.
    /// </summary>
    internal IReadOnlyList<EntityInstance> SnapshotRoots()
    {
        EnsureIndexLoaded();

        string[] rootIds;
        lock (_indexLock)
        {
            if (_rootIds.Count == 0)
            {
                return [];
            }

            rootIds = _rootIds.ToArray();
        }

        return LoadMany(rootIds);
    }

    /// <summary>
    /// Reads a point-in-time snapshot of every persisted entity in <see cref="RootDirectory"/> for
    /// <see cref="FileSystemEntityQuery"/>. Ignores hidden temp files and log-only envelopes.
    /// </summary>
    internal IReadOnlyList<EntityInstance> Snapshot()
    {
        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var items = new List<EntityInstance>();
        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith('.'))
            {
                continue;
            }

            lock (FileSystemPathGuard.GetPathLock(file))
            {
                var envelope = ReadEnvelopeOrNull(file);
                if (envelope?.Entity is not null)
                {
                    items.Add(envelope.Entity.ToInstance());
                }
            }
        }

        return items;
    }

    private IReadOnlyList<EntityInstance> LoadMany(string[] ids)
    {
        var items = new List<EntityInstance>(ids.Length);
        foreach (var id in ids)
        {
            var loaded = Load(id);
            if (loaded is not null)
            {
                items.Add(loaded);
            }
        }

        return items;
    }

    private void EnsureIndexLoaded()
    {
        lock (_indexLock)
        {
            if (_indexLoaded)
            {
                return;
            }
        }

        var scanned = new List<EntityIndexEntry>();
        if (Directory.Exists(RootDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(RootDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith('.'))
                {
                    continue;
                }

                lock (FileSystemPathGuard.GetPathLock(file))
                {
                    var envelope = ReadEnvelopeOrNull(file);
                    if (envelope?.Entity is { } e)
                    {
                        scanned.Add(new EntityIndexEntry(e.Id, e.ParentId, e.EntityType, e.State, e.Status, e.Seq));
                    }
                }
            }
        }

        lock (_indexLock)
        {
            if (_indexLoaded)
            {
                return;
            }

            foreach (var entry in scanned)
            {
                AddOrUpdateIndexLocked(entry);
            }

            _indexLoaded = true;
        }
    }

    private void UpsertIndexEntry(EntityFileRecord record)
    {
        lock (_indexLock)
        {
            AddOrUpdateIndexLocked(new EntityIndexEntry(
                record.Id,
                record.ParentId,
                record.EntityType,
                record.State,
                record.Status,
                record.Seq));
        }
    }

    private void AddOrUpdateIndexLocked(EntityIndexEntry entry)
    {
        if (_indexById.TryGetValue(entry.Id, out var existing) && existing.Seq > entry.Seq)
        {
            return;
        }

        _indexById[entry.Id] = entry;
        if (entry.ParentId is null)
        {
            _rootIds.Add(entry.Id);
        }
        else
        {
            if (!_childrenByParent.TryGetValue(entry.ParentId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _childrenByParent[entry.ParentId] = set;
            }

            set.Add(entry.Id);
        }
    }

    private void SaveCore(EntityInstance entity, TransitionRecord? record)
    {
        var path = FileSystemPathGuard.ResolveEntityFile(RootDirectory, entity.Id);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var envelope = ReadEnvelopeOrNull(path);
            if (envelope?.Entity is null)
            {
                throw new ConcurrencyException($"Entity '{entity.Id}' does not exist.");
            }

            if (envelope.Entity.Seq != entity.Seq)
            {
                throw new ConcurrencyException(
                    $"Stale write to '{entity.Id}': expected seq {envelope.Entity.Seq}, got {entity.Seq}.");
            }

            // Preserve creation-time immutable fields (DefinitionId, DefinitionVersion, CreatedUtc,
            // ParentId) and advance Seq on the persisted copy without mutating the caller's entity.
            var updated = new EntityFileRecord
            {
                Id = envelope.Entity.Id,
                EntityType = envelope.Entity.EntityType,
                DefinitionId = envelope.Entity.DefinitionId,
                DefinitionVersion = envelope.Entity.DefinitionVersion,
                CreatedUtc = envelope.Entity.CreatedUtc,
                ParentId = envelope.Entity.ParentId,
                State = entity.State,
                Status = entity.Status,
                Data = entity.Data.DeepClone().AsObject(),
                Seq = entity.Seq + 1,
                ClosedAt = entity.ClosedAt,
            };

            envelope.Entity = updated;
            if (record is not null)
            {
                envelope.Log.Add(TransitionFileRecord.FromDomain(record));
            }

            WriteEnvelope(path, envelope);
            UpsertIndexEntry(updated);
        }
    }

    private readonly record struct EntityIndexEntry(
        string Id,
        string? ParentId,
        string EntityType,
        string State,
        EntityStatus Status,
        long Seq);

    private static EntityFileEnvelope? ReadEnvelopeOrNull(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<EntityFileEnvelope>(json, FileSystemJson.Pretty)
            ?? throw new InvalidDataException($"Entity file '{path}' deserialized to null.");
    }

    private static void WriteEnvelope(string path, EntityFileEnvelope envelope)
    {
        var json = JsonSerializer.Serialize(envelope, FileSystemJson.Pretty) + "\n";
        FileSystemPathGuard.AtomicWriteText(path, json);
    }
}
