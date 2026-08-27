using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The catalog is not decorative: the Workflows module seeds its embedded triage definition
/// through it at boot and registers from what it reads back. Without this the versioning semantics
/// would be unexercised by anything but tests until Slice 2.</summary>
[Collection(KeycloakCollection.Name)]
public class SeededDefinitionTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
    }

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task The_triage_workflow_is_in_the_catalog_after_boot()
    {
        var listed = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions?type=Workflow");

        listed!.Items.Should().Contain(d => d.Id == "triage-workflow" && d.Version == 1);
    }

    [Fact]
    public async Task The_seeded_text_is_readable_and_non_empty()
    {
        var body = await _client.GetFromJsonAsync<DefinitionPayload>("/v1/definitions/triage-workflow");

        body!.Kind.Should().Be("Workflow");
        body.Text.Should().NotBeNullOrWhiteSpace();
    }

    private sealed class DefinitionPayload
    {
        public string Id { get; set; } = "";
        public int Version { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
    }

    private sealed class ListPayload
    {
        public DefinitionPayload[] Items { get; set; } = [];
    }
}
