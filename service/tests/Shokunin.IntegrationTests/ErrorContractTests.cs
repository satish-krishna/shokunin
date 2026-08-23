using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

public class ErrorContractTests : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new();

    public async Task InitializeAsync() => await ((IAsyncLifetime)_factory).InitializeAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_modeled_not_found_is_problem_details()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/v1/instances/no-such-instance");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task A_validation_failure_is_problem_details()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/v1/__test/echo", new { name = "" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task An_unhandled_exception_is_problem_details_and_leaks_nothing()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/v1/__test/throw");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        body.Should().Contain("correlationId");
        body.Should().NotContain("deliberate test failure");
        body.Should().NotContain("Exception");
        body.Should().NotContain("at Shokunin");
    }
}
