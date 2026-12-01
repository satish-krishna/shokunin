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

            var envelope = new EntityFileEnvelope
            {
                Entity = EntityFileRecord.From(entity, entity.Seq),
                Log = existing?.Log ?? [],
            };

            WriteEnvelope(path, envelope);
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

            // Preserve creation-time immutable fields (DefinitionId, DefinitionVersion, CreatedUtc)
            // and advance Seq on the persisted copy without mutating the caller's entity.
            var updated = new EntityFileRecord
            {
                Id = envelope.Entity.Id,
                EntityType = envelope.Entity.EntityType,
                DefinitionId = envelope.Entity.DefinitionId,
                DefinitionVersion = envelope.Entity.DefinitionVersion,
                CreatedUtc = envelope.Entity.CreatedUtc,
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
        }
    }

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
