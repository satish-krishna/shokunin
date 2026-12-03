using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.FileSystem;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// Runs the shared <see cref="CommandStoreContractTests"/> suite against
/// <see cref="FileSystemCommandStore"/> backed by a temporary directory per fact, plus
/// file-system-specific checks verifying JSON enum-name persistence and path-traversal rejection.
/// </summary>
public sealed class FileSystemCommandStoreTests : CommandStoreContractTests, IDisposable
{
    private readonly List<string> _tempDirs = [];
    private string? _currentDir;

    protected override ICommandStore NewStore()
    {
        _currentDir = Path.Combine(Path.GetTempPath(), $"shokunin_fs_cmds_{Guid.NewGuid():N}");
        _tempDirs.Add(_currentDir);
        return new FileSystemCommandStore(_currentDir);
    }

    protected override ICommandStore NewStoreOnSameData()
    {
        if (_currentDir is null)
        {
            throw new InvalidOperationException("NewStore must be called before NewStoreOnSameData.");
        }

        return new FileSystemCommandStore(_currentDir);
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
    public async Task Status_is_persisted_as_the_enum_name_not_its_ordinal()
    {
        var store = NewStore();
        await store.Create(
            new CommandRecord(
                "cmd-1", "E1", "prd.approved", "fingerprint-a", PreDispatchSeq: 3,
                CommandStatus.Pending, Detail: null, DateTime.UtcNow, ResolvedUtc: null),
            CancellationToken.None);
        await store.Resolve("cmd-1", CommandStatus.Applied, null, DateTime.UtcNow, CancellationToken.None);

        var filePath = Path.Combine(_currentDir!, "cmd-1.json");
        File.Exists(filePath).Should().BeTrue();

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(filePath));
        var status = doc.RootElement.GetProperty("status");
        status.ValueKind.Should().Be(JsonValueKind.String, "an ordinal write would store a number, not a string");
        status.GetString().Should().Be(nameof(CommandStatus.Applied));
    }

    [Fact]
    public async Task Path_traversal_in_command_id_is_rejected()
    {
        var store = NewStore();

        var act = () => store.Read("../escape", CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
