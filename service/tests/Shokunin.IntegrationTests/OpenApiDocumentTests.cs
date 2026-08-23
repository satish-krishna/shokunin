using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

public class OpenApiDocumentTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public async Task InitializeAsync() => await ((IAsyncLifetime)_factory).InitializeAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task The_document_is_served_and_lists_the_versioned_instance_route()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/swagger/v1/swagger.json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("paths")
            .TryGetProperty("/v1/instances/{id}", out _).Should().BeTrue();
    }
}
