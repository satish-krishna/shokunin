using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// Shared path-safety, atomic-write, and per-path locking primitives for file-system-backed stores.
/// Every caller-supplied identifier is validated as a single path segment before resolving beneath
/// the store's root directory so malformed ids can never escape the folder.
/// </summary>
public static class FileSystemPathGuard
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.Ordinal);
    private static readonly char[] InvalidSegmentChars = Path.GetInvalidFileNameChars()
        .Concat(['/', '\\', '\0'])
        .Distinct()
        .ToArray();

    /// <summary>Returns an in-process synchronization monitor keyed by normalized full path.</summary>
    public static object GetPathLock(string fullPath) =>
        PathLocks.GetOrAdd(Path.GetFullPath(fullPath), static _ => new object());

    /// <summary>Normalizes a non-empty root directory path.</summary>
    public static string NormalizeRoot(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory is required.", nameof(rootDirectory));
        }

        return Path.GetFullPath(rootDirectory);
    }

    /// <summary>Validates that <paramref name="segment"/> is a safe single file or folder name.</summary>
    public static void ValidateSegment(string segment, string paramName)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            throw new ArgumentException("Identifier is required.", paramName);
        }

        if (segment is "." or ".." || segment.IndexOfAny(InvalidSegmentChars) >= 0)
        {
            throw new ArgumentException(
                $"Identifier '{segment}' contains characters that are not valid in a file or directory name.",
                paramName);
        }
    }

    /// <summary>Resolves <c>&lt;rootDirectory&gt;/&lt;entityId&gt;.json</c> and proves containment beneath root.</summary>
    public static string ResolveEntityFile(string rootDirectory, string entityId)
    {
        var fullRoot = NormalizeRoot(rootDirectory);
        ValidateSegment(entityId, nameof(entityId));
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, $"{entityId}.json"));
        EnsureContained(fullRoot, candidate, nameof(entityId));
        return candidate;
    }

    /// <summary>Resolves <c>&lt;rootDirectory&gt;/&lt;commandId&gt;.json</c> and proves containment beneath root.</summary>
    public static string ResolveCommandFile(string rootDirectory, string commandId)
    {
        var fullRoot = NormalizeRoot(rootDirectory);
        ValidateSegment(commandId, nameof(commandId));
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, $"{commandId}.json"));
        EnsureContained(fullRoot, candidate, nameof(commandId));
        return candidate;
    }

    /// <summary>Resolves <c>&lt;rootDirectory&gt;/&lt;definitionId&gt;</c> and proves containment beneath root.</summary>
    public static string ResolveDefinitionDirectory(string rootDirectory, string definitionId)
    {
        var fullRoot = NormalizeRoot(rootDirectory);
        ValidateSegment(definitionId, nameof(definitionId));
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, definitionId));
        EnsureContained(fullRoot, candidate, nameof(definitionId));
        return candidate;
    }

    /// <summary>Resolves <c>&lt;rootDirectory&gt;/&lt;definitionId&gt;/v&lt;version&gt;.json</c>.</summary>
    public static string ResolveDefinitionTextFile(string rootDirectory, string definitionId, int version)
    {
        if (version < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(version), "Definition version must be at least 1.");
        }

        var dir = ResolveDefinitionDirectory(rootDirectory, definitionId);
        return Path.Combine(dir, $"v{version}.json");
    }

    /// <summary>Resolves <c>&lt;rootDirectory&gt;/&lt;definitionId&gt;/v&lt;version&gt;.meta.json</c>.</summary>
    public static string ResolveDefinitionMetaFile(string rootDirectory, string definitionId, int version)
    {
        if (version < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(version), "Definition version must be at least 1.");
        }

        var dir = ResolveDefinitionDirectory(rootDirectory, definitionId);
        return Path.Combine(dir, $"v{version}.meta.json");
    }

    /// <summary>
    /// Atomically replaces <paramref name="targetPath"/> by writing UTF-8 (no BOM) to a sibling
    /// temporary file, flushing to disk, and moving it over the target path.
    /// </summary>
    public static void AtomicWriteText(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException($"Target path '{targetPath}' has no parent directory.", nameof(targetPath));
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Atomically claims <paramref name="targetPath"/> using <see cref="FileMode.CreateNew"/> and
    /// writes UTF-8 (no BOM) content. Returns <see langword="false"/> if the file already exists.
    /// </summary>
    public static bool TryCreateNewText(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException($"Target path '{targetPath}' has no parent directory.", nameof(targetPath));
        Directory.CreateDirectory(directory);

        FileStream stream;
        try
        {
            stream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (File.Exists(targetPath))
        {
            return false;
        }

        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            return true;
        }
        catch
        {
            TryDeleteQuietly(targetPath);
            throw;
        }
    }

    private static void EnsureContained(string fullRoot, string candidatePath, string paramName)
    {
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!candidatePath.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("Resolved path escapes the store root directory.", paramName);
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of a failed temporary or partial file.
        }
    }
}
