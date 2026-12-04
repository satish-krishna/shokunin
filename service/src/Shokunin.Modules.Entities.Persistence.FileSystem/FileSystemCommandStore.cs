using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Persistence.FileSystem;
using Shokunin.SharedKernel;

namespace Shokunin.Modules.Entities.Persistence.FileSystem;

/// <summary>
/// Folder-backed <see cref="ICommandStore"/> storing one pretty-printed camelCase JSON file per
/// command at <c>&lt;rootDirectory&gt;/&lt;commandId&gt;.json</c>, behaviorally identical to
/// <c>PgCommandStore</c> and <c>MongoCommandStore</c> and proven by the shared
/// <c>CommandStoreContractTests</c> suite.
/// </summary>
/// <remarks>
/// Designed for single-process desktop/local hosts using <c>InProcessEntityLock</c>. Every operation
/// serializes on <see cref="FileSystemPathGuard.GetPathLock"/> per command file and commits via
/// <see cref="FileSystemPathGuard.AtomicWriteText"/> (temp file + flush to disk + atomic move),
/// ensuring duplicate <see cref="Create"/> calls return <see cref="Error.Conflict"/>, concurrent
/// <see cref="TryClaim"/> calls yield at most one winner, and terminal statuses are never overwritten.
/// </remarks>
public sealed class FileSystemCommandStore : ICommandStore
{
    private static readonly string PendingName = CommandStatus.Pending.ToString();
    private static readonly string InFlightName = CommandStatus.InFlight.ToString();
    private static readonly string DeferredName = CommandStatus.Deferred.ToString();

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public FileSystemCommandStore(string rootDirectory)
    {
        RootDirectory = FileSystemPathGuard.NormalizeRoot(rootDirectory);
    }

    public string RootDirectory { get; }

    public Task<CommandRecord?> Read(string commandId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = FileSystemPathGuard.ResolveCommandFile(RootDirectory, commandId);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var doc = ReadDocumentOrNull(path);
            return Task.FromResult(doc is null ? null : ToRecord(doc));
        }
    }

    public Task<Result<Unit>> Create(CommandRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ct.ThrowIfCancellationRequested();
        var path = FileSystemPathGuard.ResolveCommandFile(RootDirectory, record.CommandId);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            if (File.Exists(path))
            {
                return Task.FromResult<Result<Unit>>(
                    Error.Conflict($"command {record.CommandId} already exists"));
            }

            var doc = new CommandFileDocument
            {
                CommandId = record.CommandId,
                EntityId = record.EntityId,
                EventType = record.EventType,
                Fingerprint = record.Fingerprint,
                PreDispatchSeq = record.PreDispatchSeq,
                Status = record.Status.ToString(),
                Detail = record.Detail,
                CreatedUtc = DateTime.SpecifyKind(record.CreatedUtc, DateTimeKind.Utc),
                ClaimedUtc = null,
                ResolvedUtc = record.ResolvedUtc is { } resolved
                    ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc)
                    : null,
                PayloadJson = record.PayloadJson,
                Actor = record.Actor,
            };

            WriteDocument(path, doc);
            return Task.FromResult<Result<Unit>>(Unit.Value);
        }
    }

    public Task<Result<bool>> TryClaim(
        string commandId, DateTime claimedUtc, DateTime reclaimStaleClaimsBefore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = FileSystemPathGuard.ResolveCommandFile(RootDirectory, commandId);
        var normalizedClaimedUtc = DateTime.SpecifyKind(claimedUtc, DateTimeKind.Utc);
        var staleCutoff = DateTime.SpecifyKind(reclaimStaleClaimsBefore, DateTimeKind.Utc);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var doc = ReadDocumentOrNull(path);
            if (doc is null)
            {
                return Task.FromResult<Result<bool>>(
                    Error.NotFound($"command {commandId} not found"));
            }

            var isClaimable = string.Equals(doc.Status, PendingName, StringComparison.Ordinal)
                || string.Equals(doc.Status, DeferredName, StringComparison.Ordinal)
                || (string.Equals(doc.Status, InFlightName, StringComparison.Ordinal)
                    && doc.ClaimedUtc is { } existingClaim
                    && DateTime.SpecifyKind(existingClaim, DateTimeKind.Utc) < staleCutoff);

            if (!isClaimable)
            {
                return Task.FromResult<Result<bool>>(false);
            }

            doc.Status = InFlightName;
            doc.ClaimedUtc = normalizedClaimedUtc;
            WriteDocument(path, doc);
            return Task.FromResult<Result<bool>>(true);
        }
    }

    public Task<Result<Unit>> Defer(string commandId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = FileSystemPathGuard.ResolveCommandFile(RootDirectory, commandId);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var doc = ReadDocumentOrNull(path);
            if (doc is null)
            {
                return Task.FromResult<Result<Unit>>(
                    Error.NotFound($"command {commandId} not found"));
            }

            var isNonTerminal = string.Equals(doc.Status, PendingName, StringComparison.Ordinal)
                || string.Equals(doc.Status, InFlightName, StringComparison.Ordinal)
                || string.Equals(doc.Status, DeferredName, StringComparison.Ordinal);
            if (!isNonTerminal)
            {
                return Task.FromResult<Result<Unit>>(Unit.Value);
            }

            doc.Status = DeferredName;
            doc.ClaimedUtc = null;
            WriteDocument(path, doc);
            return Task.FromResult<Result<Unit>>(Unit.Value);
        }
    }

    public Task<IReadOnlyList<CommandRecord>> ListDeferred(string entityId, CancellationToken ct) =>
        Task.FromResult(ScanDeferred(entityId, ct));

    public Task<IReadOnlyList<CommandRecord>> ListAllDeferred(CancellationToken ct) =>
        Task.FromResult(ScanDeferred(entityId: null, ct));

    public Task<Result<Unit>> Resolve(
        string commandId, CommandStatus status, string? detail, DateTime resolvedUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = FileSystemPathGuard.ResolveCommandFile(RootDirectory, commandId);

        lock (FileSystemPathGuard.GetPathLock(path))
        {
            var doc = ReadDocumentOrNull(path);
            if (doc is null)
            {
                return Task.FromResult<Result<Unit>>(
                    Error.NotFound($"command {commandId} not found"));
            }

            // Scoped to the non-terminal statuses: once resolved, a later Resolve is a no-op
            // rather than a contradicting overwrite (see ICommandStore.Resolve's remarks).
            var isNonTerminal = string.Equals(doc.Status, PendingName, StringComparison.Ordinal)
                || string.Equals(doc.Status, InFlightName, StringComparison.Ordinal)
                || string.Equals(doc.Status, DeferredName, StringComparison.Ordinal);
            if (!isNonTerminal)
            {
                return Task.FromResult<Result<Unit>>(Unit.Value);
            }

            doc.Status = status.ToString();
            doc.Detail = detail;
            doc.ResolvedUtc = DateTime.SpecifyKind(resolvedUtc, DateTimeKind.Utc);
            WriteDocument(path, doc);
            return Task.FromResult<Result<Unit>>(Unit.Value);
        }
    }

    private IReadOnlyList<CommandRecord> ScanDeferred(string? entityId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var results = new List<CommandRecord>();
        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            lock (FileSystemPathGuard.GetPathLock(path))
            {
                var doc = ReadDocumentOrNull(path);
                if (doc is null)
                {
                    continue;
                }

                if (!string.Equals(doc.Status, DeferredName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entityId is not null && !string.Equals(doc.EntityId, entityId, StringComparison.Ordinal))
                {
                    continue;
                }

                results.Add(ToRecord(doc));
            }
        }

        return results
            .OrderBy(r => r.CreatedUtc)
            .ThenBy(r => r.CommandId, StringComparer.Ordinal)
            .ToList();
    }

    private static CommandFileDocument? ReadDocumentOrNull(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<CommandFileDocument>(json, JsonOptions)
            ?? throw new InvalidDataException($"Command file '{path}' deserialized to null.");
    }

    private static void WriteDocument(string path, CommandFileDocument doc)
    {
        var json = JsonSerializer.Serialize(doc, JsonOptions) + "\n";
        FileSystemPathGuard.AtomicWriteText(path, json);
    }

    private static CommandRecord ToRecord(CommandFileDocument doc) => new(
        doc.CommandId,
        doc.EntityId,
        doc.EventType,
        doc.Fingerprint,
        doc.PreDispatchSeq,
        Enum.Parse<CommandStatus>(doc.Status),
        doc.Detail,
        DateTime.SpecifyKind(doc.CreatedUtc, DateTimeKind.Utc),
        doc.ResolvedUtc is { } resolved ? DateTime.SpecifyKind(resolved, DateTimeKind.Utc) : null,
        doc.PayloadJson,
        doc.Actor);

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }

    private sealed class CommandFileDocument
    {
        public required string CommandId { get; set; }
        public required string EntityId { get; set; }
        public required string EventType { get; set; }
        public required string Fingerprint { get; set; }
        public required long PreDispatchSeq { get; set; }
        public required string Status { get; set; }
        public string? Detail { get; set; }
        public required DateTime CreatedUtc { get; set; }
        public DateTime? ClaimedUtc { get; set; }
        public DateTime? ResolvedUtc { get; set; }
        public string? PayloadJson { get; set; }
        public string? Actor { get; set; }
    }
}
