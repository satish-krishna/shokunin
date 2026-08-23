using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;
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

    [Fact]
    public async Task Anonymous_current_user_is_registered_when_the_flag_is_off()
    {
        await using var factory = new SkeletonAppFactory();
        await ((IAsyncLifetime)factory).InitializeAsync();
        _ = factory.CreateClient();

        using var scope = factory.Services.CreateScope();
        var currentUser = scope.ServiceProvider.GetRequiredService<ICurrentUser>();

        // HeaderCurrentUser and AnonymousCurrentUser are internal to Shokunin.Host, and this
        // project has no InternalsVisibleTo grant, so the concrete type is asserted by name
        // rather than by type reference.
        currentUser.GetType().Name.Should().Be("AnonymousCurrentUser");
    }

    [Fact]
    public async Task Header_current_user_is_registered_when_the_flag_is_on()
    {
        await using var factory = new SkeletonAppFactory { AllowActorHeader = true };
        await ((IAsyncLifetime)factory).InitializeAsync();
        _ = factory.CreateClient();

        using var scope = factory.Services.CreateScope();
        var currentUser = scope.ServiceProvider.GetRequiredService<ICurrentUser>();

        currentUser.GetType().Name.Should().Be("HeaderCurrentUser");
    }
}
