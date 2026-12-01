using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.FileSystem;
using Shokunin.Persistence.FileSystem;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Runs the shared <see cref="DefinitionStoreContractTests"/> suite against
/// <see cref="FileSystemDefinitionStore"/> backed by a temporary directory per catalog, plus
/// file-system-specific checks verifying Git-friendly layout and interoperability with
/// <see cref="FileSystemDefinitionTextResolver"/>.
/// </summary>
public sealed class FileSystemDefinitionStoreTests : DefinitionStoreContractTests, IDisposable
{
    private readonly List<string> _tempDirs = [];
    private string? _currentDir;

    protected override IDefinitionStore NewStore()
    {
        _currentDir = Path.Combine(Path.GetTempPath(), $"shokunin_fs_defs_{Guid.NewGuid():N}");
        _tempDirs.Add(_currentDir);
        return new FileSystemDefinitionStore(_currentDir, Races.For<FileSystemDefinitionStore>());
    }

    protected override IDefinitionStore NewStoreOnSameData()
    {
        if (_currentDir is null)
        {
            throw new InvalidOperationException("NewStore must be called before NewStoreOnSameData.");
        }

        return new FileSystemDefinitionStore(_currentDir, Races.For<FileSystemDefinitionStore>());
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

    [Fact]
    public async Task Published_version_writes_verbatim_json_readable_by_FileSystemDefinitionTextResolver()
    {
        const string verbatim = "{\n  \"entityType\": \"order\",\n  \"initial\": \"created\"\n}\n";
        var store = NewStore();

        var published = await store.Publish(
            new DefinitionDraft("order", DefinitionKind.Statechart, verbatim, "user:alice"),
            CancellationToken.None);

        published.IsSuccess.Should().BeTrue();

        var textFile = Path.Combine(_currentDir!, "order", "v1.json");
        var metaFile = Path.Combine(_currentDir!, "order", "v1.meta.json");
        File.Exists(textFile).Should().BeTrue();
        File.Exists(metaFile).Should().BeTrue();
        File.ReadAllText(textFile).Should().Be(verbatim);

        var resolver = new FileSystemDefinitionTextResolver(_currentDir!);
        (await resolver.Resolve("order", 1, CancellationToken.None)).Should().Be(verbatim);
    }

    [Fact]
    public async Task Path_traversal_in_definition_id_is_rejected()
    {
        var store = NewStore();

        var act = () => store.Get("../escape", 1, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
