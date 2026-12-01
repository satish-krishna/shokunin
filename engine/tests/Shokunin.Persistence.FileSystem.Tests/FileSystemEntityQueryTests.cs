using System;
using System.Collections.Generic;
using System.IO;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Statecharts.Runtime;

namespace Shokunin.Persistence.FileSystem.Tests;

/// <summary>
/// Runs the shared <see cref="EntityQueryContractTests"/> suite against
/// <see cref="FileSystemEntityQuery"/> over <see cref="FileSystemEntityStore"/>.
/// </summary>
public sealed class FileSystemEntityQueryTests : EntityQueryContractTests, IDisposable
{
    private readonly List<string> _tempDirs = [];

    protected override (IEntityStore Store, IEntityQuery Query) NewPair()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"shokunin_fs_query_{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        var store = new FileSystemEntityStore(dir);
        return (store, new FileSystemEntityQuery(store));
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
