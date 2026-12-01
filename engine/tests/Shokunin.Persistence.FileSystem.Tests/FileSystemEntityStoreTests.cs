using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Persistence.Contract.Tests;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.Persistence.FileSystem.Tests;

/// <summary>
/// Runs the shared <see cref="EntityStoreContractTests"/> suite against
/// <see cref="FileSystemEntityStore"/> plus file-system-specific invariants (exact filename layout,
/// reload across fresh instances, Git-friendly pretty camelCase JSON, path-traversal guards, and
/// concurrent create races).
/// </summary>
public sealed class FileSystemEntityStoreTests : EntityStoreContractTests, IDisposable
{
    private readonly List<string> _tempDirs = [];

    protected override IEntityStore NewStore() => new FileSystemEntityStore(CreateTempDir());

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
    public void Entity_is_stored_at_pseudo_key_json_and_survives_store_restart()
    {
        var dir = CreateTempDir();
        var store1 = new FileSystemEntityStore(dir);
        var key = PseudoKey.New().ToString();

        store1.Create(new EntityInstance
        {
            Id = key,
            EntityType = "order",
            DefinitionId = "order-lifecycle",
            DefinitionVersion = 2,
            State = "draft",
            Status = EntityStatus.InProgress,
            Data = new JsonObject { ["customer"] = "acme", ["total"] = 125 },
            Seq = 0,
            CreatedUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
        });

        var entity = store1.Load(key)!;
        entity.State = "submitted";
        var transitionId = PseudoKey.New();
        store1.SaveWithLog(
            entity,
            new TransitionRecord(transitionId, key, 0, "draft", "submit", "total > 0", "submitted", "user:alice", DateTimeOffset.UnixEpoch));

        var expectedFile = Path.Combine(dir, $"{key}.json");
        File.Exists(expectedFile).Should().BeTrue("each entity lives in <root>/<id>.json");

        var rawJson = File.ReadAllText(expectedFile);
        rawJson.Should().Contain("\"status\": \"inProgress\"");
        rawJson.Should().Contain($"\"id\": \"{transitionId.Value}\"");
        rawJson.Should().Contain("\n", "file should be pretty-printed for clean Git diffs");

        // Fresh store pointing at the same folder reads back the exact entity and log.
        var store2 = new FileSystemEntityStore(dir);
        var reloaded = store2.Load(key)!;
        reloaded.State.Should().Be("submitted");
        reloaded.Status.Should().Be(EntityStatus.InProgress);
        reloaded.Seq.Should().Be(1);
        reloaded.DefinitionId.Should().Be("order-lifecycle");
        reloaded.DefinitionVersion.Should().Be(2);
        reloaded.Data["customer"]!.GetValue<string>().Should().Be("acme");

        var log = store2.Log(key);
        log.Should().ContainSingle();
        log[0].Id.Should().Be(transitionId);
        log[0].To.Should().Be("submitted");
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("sub/nested")]
    [InlineData("sub\\nested")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("   ")]
    public void Path_traversal_and_invalid_ids_are_rejected(string badId)
    {
        var store = new FileSystemEntityStore(CreateTempDir());

        var act = () => store.Load(badId);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Concurrent_creates_for_the_same_id_allow_exactly_one_winner()
    {
        var dir = CreateTempDir();
        const int racers = 8;

        var tasks = Enumerable.Range(0, racers).Select(i => Task.Run(() =>
        {
            var store = new FileSystemEntityStore(dir);
            try
            {
                store.Create(new EntityInstance
                {
                    Id = "race-entity",
                    EntityType = "ticket",
                    DefinitionId = "ticket",
                    DefinitionVersion = 1,
                    State = $"s{i}",
                    Status = EntityStatus.InProgress,
                    Data = new JsonObject(),
                    Seq = 0,
                    CreatedUtc = DateTime.UtcNow,
                });
                return true;
            }
            catch (ConcurrencyException)
            {
                return false;
            }
        }));

        var outcomes = await Task.WhenAll(tasks);

        outcomes.Count(won => won).Should().Be(1);
        outcomes.Count(won => !won).Should().Be(racers - 1);
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"shokunin_fs_entities_{Guid.NewGuid():N}");
        _tempDirs.Add(dir);
        return dir;
    }
}
