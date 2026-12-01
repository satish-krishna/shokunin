using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.Persistence.FileSystem.Tests;

public sealed class FileSystemDefinitionTextResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shokunin_fs_resolver_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Resolves_exact_version_text_verbatim()
    {
        const string expected = "{\n  \"entityType\": \"ticket\",\n  \"initial\": \"open\"\n}\n";
        var path = Path.Combine(_root, "ticket", "v2.json");
        FileSystemPathGuard.AtomicWriteText(path, expected);

        var resolver = new FileSystemDefinitionTextResolver(_root);

        var text = await resolver.Resolve("ticket", 2, CancellationToken.None);

        text.Should().Be(expected);
    }

    [Fact]
    public async Task Returns_null_when_definition_or_version_does_not_exist()
    {
        var resolver = new FileSystemDefinitionTextResolver(_root);

        (await resolver.Resolve("missing", 1, CancellationToken.None)).Should().BeNull();
        (await resolver.Resolve("ticket", 0, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Rejects_path_traversal_in_definition_id()
    {
        var resolver = new FileSystemDefinitionTextResolver(_root);

        var act = () => resolver.Resolve("../escape", 1, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
