using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Persistence.FileSystem;
using Shokunin.SharedKernel;
using Shokunin.Statecharts.Runtime;
using Shokunin.Workflows.Json;

namespace Shokunin.Modules.Definitions.Persistence.FileSystem;

/// <summary>
/// Folder-backed <see cref="IDefinitionStore"/> designed for GitOps repositories. Each published
/// version is written as two files under <c>&lt;rootDirectory&gt;/&lt;definitionId&gt;/</c>:
/// <list type="bullet">
///   <item><description><c>v&lt;version&gt;.json</c> — the exact verbatim definition bytes (readable directly by <see cref="FileSystemDefinitionTextResolver"/>).</description></item>
///   <item><description><c>v&lt;version&gt;.meta.json</c> — pretty-printed camelCase metadata (kind, content hash, status, createdUtc, createdBy).</description></item>
/// </list>
/// Version assignment is arbitrated atomically by <see cref="FileMode.CreateNew"/> on
/// <c>v&lt;version&gt;.json</c>, matching the unique-index retry contract proven by
/// <c>DefinitionStoreContractTests</c>.
/// </summary>
public sealed class FileSystemDefinitionStore : IDefinitionStore
{
    private const int PublishAttempts = 8;
    private const int MetaWaitAttempts = 20;
    private static readonly TimeSpan MetaWaitDelay = TimeSpan.FromMilliseconds(5);

    private static readonly JsonSerializerOptions PrettyJson = CreatePrettyJson();

    private readonly ILogger<FileSystemDefinitionStore> _logger;

    public FileSystemDefinitionStore(string rootDirectory, ILogger<FileSystemDefinitionStore> logger)
    {
        RootDirectory = FileSystemPathGuard.NormalizeRoot(rootDirectory);
        _logger = logger;
    }

    public string RootDirectory { get; }

    public async Task<Result<PublishOutcome>> Publish(DefinitionDraft draft, CancellationToken ct)
    {
        var defDir = FileSystemPathGuard.ResolveDefinitionDirectory(RootDirectory, draft.Id);
        var hash = DefinitionContentHash.Of(draft.Text);

        for (var attempt = 0; attempt < PublishAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var (latestMeta, maxClaimedVersion) = await ReadLatestMetaForPublish(defDir, ct);

            // Yield between reading the head and claiming the next version file so concurrent
            // publishes interleave their read and write phases the same way async DB drivers do,
            // even when an empty directory completes the read synchronously.
            await Task.Yield();

            if (latestMeta is not null
                && latestMeta.Status == DefinitionStatus.Active
                && latestMeta.Kind == draft.Kind
                && string.Equals(latestMeta.ContentHash, hash, StringComparison.Ordinal))
            {
                var existingTextPath = Path.Combine(defDir, $"v{latestMeta.Version}.json");
                var existingText = await File.ReadAllTextAsync(existingTextPath, ct);
                return new PublishOutcome(ToRecord(latestMeta, existingText), Created: false);
            }

            var version = Math.Max(latestMeta?.Version ?? 0, maxClaimedVersion) + 1;
            var textPath = Path.Combine(defDir, $"v{version}.json");
            var metaPath = Path.Combine(defDir, $"v{version}.meta.json");

            if (!FileSystemPathGuard.TryCreateNewText(textPath, draft.Text))
            {
                _logger.LogDebug(
                    DefinitionStoreLog.VersionRaceLost,
                    "Definition {DefinitionId} lost version {Version} to a concurrent publish on attempt {Attempt} of {Attempts}; recomputing",
                    draft.Id,
                    version,
                    attempt + 1,
                    PublishAttempts);
                continue;
            }

            var meta = new DefinitionMetadataFile
            {
                Id = draft.Id,
                Version = version,
                Kind = draft.Kind,
                ContentHash = hash,
                Status = DefinitionStatus.Active,
                CreatedUtc = DateTime.UtcNow,
                CreatedBy = draft.CreatedBy,
            };

            FileSystemPathGuard.AtomicWriteText(metaPath, JsonSerializer.Serialize(meta, PrettyJson) + "\n");
            return new PublishOutcome(ToRecord(meta, draft.Text), Created: true);
        }

        return Error.Conflict(
            $"definition {draft.Id} could not be versioned after {PublishAttempts} attempts under concurrent publishes");
    }

    public async Task<DefinitionPage> List(DefinitionQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!Directory.Exists(RootDirectory))
        {
            return new DefinitionPage([], null);
        }

        var latestPerId = new List<DefinitionMetadataFile>();

        foreach (var dir in Directory.EnumerateDirectories(RootDirectory))
        {
            ct.ThrowIfCancellationRequested();

            var folderName = Path.GetFileName(dir);
            if (folderName.StartsWith('.'))
            {
                continue;
            }

            var versions = await ReadAllMetadata(dir, ct);
            DefinitionMetadataFile? best = null;

            foreach (var meta in versions)
            {
                if (query.Kind is not null && meta.Kind != query.Kind.Value)
                {
                    continue;
                }

                if (!query.IncludeDeprecated && meta.Status != DefinitionStatus.Active)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(query.Name)
                    && !meta.Id.Contains(query.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (best is null || meta.Version > best.Version)
                {
                    best = meta;
                }
            }

            if (best is not null)
            {
                latestPerId.Add(best);
            }
        }

        var filtered = After(latestPerId, query);
        var ordered = Order(filtered, query).Take(query.Limit + 1).ToList();

        var hasMore = ordered.Count > query.Limit;
        var items = (hasMore ? ordered.Take(query.Limit) : ordered).Select(ToSummary).ToList();
        var next = hasMore && items.Count > 0
            ? new DefinitionKey(items[^1].CreatedUtc, items[^1].Id)
            : null;

        return new DefinitionPage(items, next);
    }

    public async Task<Result<DefinitionRecord>> Latest(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var defDir = FileSystemPathGuard.ResolveDefinitionDirectory(RootDirectory, id);
        if (!Directory.Exists(defDir))
        {
            return Error.NotFound($"definition {id} not found");
        }

        var versions = await ReadAllMetadata(defDir, ct);
        var latestActive = versions
            .Where(m => m.Status == DefinitionStatus.Active)
            .OrderByDescending(m => m.Version)
            .FirstOrDefault();

        if (latestActive is null)
        {
            return Error.NotFound($"definition {id} not found");
        }

        var textPath = Path.Combine(defDir, $"v{latestActive.Version}.json");
        if (!File.Exists(textPath))
        {
            return Error.NotFound($"definition {id} not found");
        }

        var text = await File.ReadAllTextAsync(textPath, ct);
        return ToRecord(latestActive, text);
    }

    public async Task<Result<DefinitionRecord>> Get(string id, int version, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (version < 1)
        {
            return Error.NotFound($"definition {id} version {version} not found");
        }

        var metaPath = FileSystemPathGuard.ResolveDefinitionMetaFile(RootDirectory, id, version);
        var textPath = FileSystemPathGuard.ResolveDefinitionTextFile(RootDirectory, id, version);

        if (!File.Exists(metaPath) || !File.Exists(textPath))
        {
            return Error.NotFound($"definition {id} version {version} not found");
        }

        var meta = await ReadMetadataFile(metaPath, ct);
        var text = await File.ReadAllTextAsync(textPath, ct);
        return ToRecord(meta, text);
    }

    public Task<Result<Unit>> Deprecate(string id, int version, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (version < 1)
        {
            return Task.FromResult<Result<Unit>>(Error.NotFound($"definition {id} version {version} not found"));
        }

        var metaPath = FileSystemPathGuard.ResolveDefinitionMetaFile(RootDirectory, id, version);

        lock (FileSystemPathGuard.GetPathLock(metaPath))
        {
            if (!File.Exists(metaPath))
            {
                return Task.FromResult<Result<Unit>>(Error.NotFound($"definition {id} version {version} not found"));
            }

            var json = File.ReadAllText(metaPath);
            var meta = JsonSerializer.Deserialize<DefinitionMetadataFile>(json, PrettyJson)
                ?? throw new InvalidDataException($"Definition metadata file '{metaPath}' deserialized to null.");

            if (meta.Status != DefinitionStatus.Deprecated)
            {
                meta.Status = DefinitionStatus.Deprecated;
                FileSystemPathGuard.AtomicWriteText(metaPath, JsonSerializer.Serialize(meta, PrettyJson) + "\n");
            }

            return Task.FromResult<Result<Unit>>(Unit.Value);
        }
    }

    private static async Task<(DefinitionMetadataFile? LatestMeta, int MaxClaimedVersion)> ReadLatestMetaForPublish(
        string defDir,
        CancellationToken ct)
    {
        if (!Directory.Exists(defDir))
        {
            return (null, 0);
        }

        for (var wait = 0; wait <= MetaWaitAttempts; wait++)
        {
            var maxTextVersion = 0;
            var maxMetaVersion = 0;

            foreach (var file in Directory.EnumerateFiles(defDir, "v*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (TryParseMetaVersion(name, out var metaVersion))
                {
                    if (metaVersion > maxMetaVersion)
                    {
                        maxMetaVersion = metaVersion;
                    }
                }
                else if (TryParseTextVersion(name, out var textVersion))
                {
                    if (textVersion > maxTextVersion)
                    {
                        maxTextVersion = textVersion;
                    }
                }
            }

            if (maxTextVersion > maxMetaVersion && wait < MetaWaitAttempts)
            {
                // A winning publisher has claimed v{maxTextVersion}.json and is writing its
                // v{maxTextVersion}.meta.json right now; wait briefly so we observe its metadata.
                await Task.Delay(MetaWaitDelay, ct);
                continue;
            }

            if (maxMetaVersion == 0)
            {
                return (null, maxTextVersion);
            }

            var metaPath = Path.Combine(defDir, $"v{maxMetaVersion}.meta.json");
            var latestMeta = await ReadMetadataFile(metaPath, ct);
            return (latestMeta, Math.Max(maxMetaVersion, maxTextVersion));
        }

        return (null, 0);
    }

    private static async Task<List<DefinitionMetadataFile>> ReadAllMetadata(string defDir, CancellationToken ct)
    {
        var results = new List<DefinitionMetadataFile>();
        foreach (var file in Directory.EnumerateFiles(defDir, "v*.meta.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (!TryParseMetaVersion(name, out _))
            {
                continue;
            }

            results.Add(await ReadMetadataFile(file, ct));
        }

        return results;
    }

    private static async Task<DefinitionMetadataFile> ReadMetadataFile(string path, CancellationToken ct)
    {
        var json = await File.ReadAllTextAsync(path, ct);
        return JsonSerializer.Deserialize<DefinitionMetadataFile>(json, PrettyJson)
            ?? throw new InvalidDataException($"Definition metadata file '{path}' deserialized to null.");
    }

    private static bool TryParseMetaVersion(string fileName, out int version)
    {
        version = 0;
        if (!fileName.StartsWith('v') || !fileName.EndsWith(".meta.json", StringComparison.Ordinal))
        {
            return false;
        }

        var span = fileName.AsSpan(1, fileName.Length - 1 - ".meta.json".Length);
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version >= 1;
    }

    private static bool TryParseTextVersion(string fileName, out int version)
    {
        version = 0;
        if (!fileName.StartsWith('v')
            || !fileName.EndsWith(".json", StringComparison.Ordinal)
            || fileName.EndsWith(".meta.json", StringComparison.Ordinal))
        {
            return false;
        }

        var span = fileName.AsSpan(1, fileName.Length - 1 - ".json".Length);
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version >= 1;
    }

    private static IEnumerable<DefinitionMetadataFile> Order(
        IEnumerable<DefinitionMetadataFile> source,
        DefinitionQuery q) =>
        (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => source
                .OrderByDescending(d => d.CreatedUtc)
                .ThenBy(d => d.Id, StringComparer.Ordinal),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => source
                .OrderBy(d => d.CreatedUtc)
                .ThenBy(d => d.Id, StringComparer.Ordinal),
            (DefinitionSort.Id, SortOrder.Desc) => source
                .OrderByDescending(d => d.Id, StringComparer.Ordinal),
            _ => source.OrderBy(d => d.Id, StringComparer.Ordinal),
        };

    private static IEnumerable<DefinitionMetadataFile> After(
        IEnumerable<DefinitionMetadataFile> source,
        DefinitionQuery q)
    {
        if (q.After is null)
        {
            return source;
        }

        var c = q.After.CreatedUtc;
        var i = q.After.Id;

        return (q.Sort, q.Order) switch
        {
            (DefinitionSort.CreatedUtc, SortOrder.Desc) => source.Where(
                d => d.CreatedUtc < c
                     || (d.CreatedUtc == c && StringComparer.Ordinal.Compare(d.Id, i) > 0)),
            (DefinitionSort.CreatedUtc, SortOrder.Asc) => source.Where(
                d => d.CreatedUtc > c
                     || (d.CreatedUtc == c && StringComparer.Ordinal.Compare(d.Id, i) > 0)),
            (DefinitionSort.Id, SortOrder.Desc) => source.Where(
                d => StringComparer.Ordinal.Compare(d.Id, i) < 0),
            _ => source.Where(d => StringComparer.Ordinal.Compare(d.Id, i) > 0),
        };
    }

    private static DefinitionRecord ToRecord(DefinitionMetadataFile meta, string text) => new(
        meta.Id,
        meta.Version,
        meta.Kind,
        text,
        meta.ContentHash,
        meta.Status,
        DateTime.SpecifyKind(meta.CreatedUtc, DateTimeKind.Utc),
        meta.CreatedBy);

    private static DefinitionSummary ToSummary(DefinitionMetadataFile meta) => new(
        meta.Id,
        meta.Version,
        meta.Kind,
        meta.ContentHash,
        meta.Status,
        DateTime.SpecifyKind(meta.CreatedUtc, DateTimeKind.Utc),
        meta.CreatedBy);

    private static JsonSerializerOptions CreatePrettyJson()
    {
        var options = new JsonSerializerOptions(ShokuninJsonOptions.Default)
        {
            WriteIndented = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }

    private sealed class DefinitionMetadataFile
    {
        public required string Id { get; set; }
        public required int Version { get; set; }
        public required DefinitionKind Kind { get; set; }
        public required string ContentHash { get; set; }
        public required DefinitionStatus Status { get; set; }
        public required DateTime CreatedUtc { get; set; }
        public string? CreatedBy { get; set; }
    }
}
