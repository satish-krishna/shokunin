using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Shokunin.SharedKernel;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>Proves ICurrentUser is populated from a validated bearer token rather than from
/// anything the caller can forge, now that the development actor header is gone.</summary>
[Collection(KeycloakCollection.Name)]
public class CurrentUserTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private sealed record EchoBody(string Name, string? Actor);

    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };

    public Task InitializeAsync() => ((IAsyncLifetime)_factory).InitializeAsync();

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    [Fact]
    public async Task Actor_is_derived_from_the_validated_token_not_a_header()
    {
        var client = _factory.CreateClient();
        // shokunin-ui (the password-grant client backing UserTokenAsync) has all six Shokunin
        // scopes registered as optional client scopes (setup-realm.sh), but none is requested here
        // -- only authentication is under test, not authorization.
        var token = await keycloak.UserTokenAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
        {
            Content = JsonContent.Create(new { name = "anything" }),
        };
        // A forged header must never override the claim-derived actor.
        request.Headers.Add("X-Shokunin-Actor", "user:mallory");

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<EchoBody>();

        body!.Actor.Should().Be("user:pm");
    }

    /// <summary>
    /// Guards the client-credentials branch specifically: shokunin-svc's service-account user is
    /// itself named "service-account-shokunin-svc" and carries a preferred_username claim of that
    /// value (the "profile" scope is a default scope on shokunin-svc too), so a naive
    /// preferred_username-first check mislabels every service token as that "user" instead of
    /// "svc:shokunin-svc". Nothing previously asserted Actor for a service principal, which is
    /// exactly how that mislabeling shipped unnoticed.
    /// </summary>
    [Fact]
    public async Task Actor_is_svc_prefixed_for_a_client_credentials_token()
    {
        var client = _factory.CreateClient();
        var token = await keycloak.ServiceTokenAsync("entities:read");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/__test/echo")
        {
            Content = JsonContent.Create(new { name = "anything" }),
        };

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<EchoBody>();

        body!.Actor.Should().Be("svc:shokunin-svc");
    }

    [Fact]
    public async Task Jwt_current_user_is_registered()
    {
        var client = _factory.CreateClient();
        var token = await keycloak.ServiceTokenAsync("entities:read");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await client.GetAsync("/v1/entities/unknown-id");

        using var scope = _factory.Services.CreateScope();
        var currentUser = scope.ServiceProvider.GetRequiredService<ICurrentUser>();

        // JwtCurrentUser is internal to Shokunin.Host, and this project has no InternalsVisibleTo
        // grant, so the concrete type is asserted by name rather than by type reference.
        currentUser.GetType().Name.Should().Be("JwtCurrentUser");
    }
}
