using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Statecharts.Runtime;
using Xunit;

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

    [Fact]
    public async Task SummarizeChildren_uses_in_memory_index_without_rescanning_unrelated_disk_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"shokunin_fs_idx_{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        var store = new FileSystemEntityStore(dir);
        var query = new FileSystemEntityQuery(store);

        var now = DateTime.UtcNow;
        store.Create(new EntityInstance
        {
            Id = "parent-1",
            EntityType = "container",
            DefinitionId = "d",
            DefinitionVersion = 1,
            State = "idle",
            Status = EntityStatus.WaitingOnHuman,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = now,
        });
        store.Create(new EntityInstance
        {
            Id = "child-1",
            ParentId = "parent-1",
            EntityType = "item",
            DefinitionId = "d",
            DefinitionVersion = 1,
            State = "open",
            Status = EntityStatus.WaitingOnHuman,
            Data = new JsonObject(),
            Seq = 0,
            CreatedUtc = now,
        });

        // Warm the in-memory index.
        (await query.SummarizeChildren("parent-1", CancellationToken.None)).Total.Should().Be(1);

        // Corrupt an unrelated entity file on disk: if SummarizeChildren or Query(ParentId)
        // scanned the directory, reading that corrupt file would throw JsonException.
        await File.WriteAllTextAsync(Path.Combine(dir, "unrelated-corrupt.json"), "{ not valid json");

        var summary = await query.SummarizeChildren("parent-1", CancellationToken.None);
        summary.Total.Should().Be(1);
        summary.ByState["open"].Should().Be(1);

        var childrenPage = await query.Query(
            new EntityQuery(null, null, null, EntitySort.Id, SortOrder.Asc, null, 50, ParentId: "parent-1"),
            CancellationToken.None);
        childrenPage.Items.Should().ContainSingle(e => e.Id == "child-1");

        // Remove the corrupt file and verify cold-start index rebuild on a fresh store instance.
        File.Delete(Path.Combine(dir, "unrelated-corrupt.json"));
        var freshStore = new FileSystemEntityStore(dir);
        var freshQuery = new FileSystemEntityQuery(freshStore);
        var rebuilt = await freshQuery.SummarizeChildren("parent-1", CancellationToken.None);
        rebuilt.Total.Should().Be(1);
        rebuilt.ByState["open"].Should().Be(1);

        // Verify RefreshIndex rebuilds after external changes.
        store.RefreshIndex();
        (await query.SummarizeChildren("parent-1", CancellationToken.None)).Total.Should().Be(1);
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
