using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Shokunin.IntegrationTests;

public class CurrentUserTests
{
    private sealed record EchoBody(string Name, string? Actor);

    [Fact]
    public async Task Actor_header_is_ignored_when_the_flag_is_off()
    {
        await using var factory = new SkeletonAppFactory();
        await ((IAsyncLifetime)factory).InitializeAsync();
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
        {
            Content = JsonContent.Create(new { name = "anything" }),
        };
        request.Headers.Add("X-Shokunin-Actor", "user:mallory");

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<EchoBody>();

        body!.Actor.Should().BeNull();
    }

    [Fact]
    public async Task Actor_header_is_honored_when_the_flag_is_on()
    {
        await using var factory = new SkeletonAppFactory { AllowActorHeader = true };
        await ((IAsyncLifetime)factory).InitializeAsync();
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
        {
            Content = JsonContent.Create(new { name = "anything" }),
        };
        request.Headers.Add("X-Shokunin-Actor", "user:pm");

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<EchoBody>();

        body!.Actor.Should().Be("user:pm");
    }
}
