using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Shokunin.Statecharts.Definition;

namespace Shokunin.Persistence.FileSystem;

/// <summary>
/// Read-only <see cref="IDefinitionTextResolver"/> backed by a folder checked into Git. Reads
/// verbatim definition JSON from <c>&lt;rootDirectory&gt;/&lt;definitionId&gt;/v&lt;version&gt;.json</c>,
/// matching the layout written by <c>FileSystemDefinitionStore</c>.
/// </summary>
public sealed class FileSystemDefinitionTextResolver : IDefinitionTextResolver
{
    public FileSystemDefinitionTextResolver(string rootDirectory)
    {
        RootDirectory = FileSystemPathGuard.NormalizeRoot(rootDirectory);
    }

    public string RootDirectory { get; }

    public async Task<string?> Resolve(string definitionId, int version, CancellationToken ct)
    {
        if (version < 1)
        {
            return null;
        }

        var path = FileSystemPathGuard.ResolveDefinitionTextFile(RootDirectory, definitionId, version);
        if (!File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllTextAsync(path, ct);
    }
}
