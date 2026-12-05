using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.Host;
using Shokunin.Modules.Definitions.Domain;
using Shokunin.Modules.Definitions.Persistence.FileSystem;
using Shokunin.Modules.Entities.Domain;
using Shokunin.Modules.Entities.Persistence.FileSystem;
using Shokunin.Persistence.FileSystem;
using Shokunin.Statecharts.Runtime;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// The structural proof for ADR-0021's one-store invariant: <c>Program.cs</c> selects exactly ONE
/// persistence provider explicitly, in code, and this test asserts that the deployed default is
/// FileSystem -- the running, composed host resolves all shared-store ports (<see cref="IEntityStore"/>,
/// <see cref="IDefinitionStore"/>, and <see cref="ICommandStore"/>) to the FileSystem implementations,
/// defaulting to <c>&lt;UserProfile&gt;/.shokunin</c> when <c>Workflows:ConnectionString</c> is unset.
/// All providers' assemblies are referenced by <c>Shokunin.Host</c> so that <c>HostComposition</c>
/// can compose any of them; what this test still catches is someone reintroducing auto-discovered
/// provider persistence (an <c>IModule</c> picked up by <c>ModuleDiscovery</c>), which would wire
/// multiple backends into one process.
/// </summary>
public class OneStoreInvariantTests
{
    [Fact]
    public async Task The_deployed_default_composes_the_FileSystem_stores()
    {
        var tempStore = Path.Combine(Path.GetTempPath(), $"shokunin_default_host_{Guid.NewGuid():N}");
        var previousConnectionString = Environment.GetEnvironmentVariable("Workflows__ConnectionString");
        Environment.SetEnvironmentVariable("Workflows__ConnectionString", tempStore);

        var factory = new WebApplicationFactory<Program>();
        try
        {
            _ = factory.CreateClient();

            using var scope = factory.Services.CreateScope();
            var entityStore = scope.ServiceProvider.GetRequiredService<IEntityStore>();
            var definitionStore = scope.ServiceProvider.GetRequiredService<IDefinitionStore>();
            var commandStore = scope.ServiceProvider.GetRequiredService<ICommandStore>();

            entityStore.Should().BeOfType<FileSystemEntityStore>();
            definitionStore.Should().BeOfType<FileSystemDefinitionStore>();
            commandStore.Should().BeOfType<FileSystemCommandStore>();
        }
        finally
        {
            try
            {
                await factory.DisposeAsync();
            }
            catch (AggregateException ex)
            {
                Console.Error.WriteLine(
                    $"OneStoreInvariantTests teardown: ignored a known workflow-core Stop() race: {ex}");
            }

            Environment.SetEnvironmentVariable("Workflows__ConnectionString", previousConnectionString);

            if (Directory.Exists(tempStore))
            {
                Directory.Delete(tempStore, recursive: true);
            }
        }
    }

    [Fact]
    public void The_default_FileSystem_store_path_is_dot_shokunin_under_user_profile()
    {
        var emptyConfig = new ConfigurationBuilder().Build();

        var resolved = HostComposition.ResolveFileSystemStorePath(emptyConfig);

        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".shokunin");
        resolved.Should().Be(expected);
    }

    [Fact]
    public void Configured_Workflows_ConnectionString_overrides_the_default_FileSystem_store_path()
    {
        var customPath = Path.Combine(Path.GetTempPath(), "custom-shokunin-store");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workflows:ConnectionString"] = customPath,
            })
            .Build();

        var resolved = HostComposition.ResolveFileSystemStorePath(config);

        resolved.Should().Be(customPath);
    }
}
