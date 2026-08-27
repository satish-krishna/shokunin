using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Testcontainers.Keycloak;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// One real Keycloak for the whole assembly. Assembly-scoped rather than per class on purpose:
/// boot to OIDC-discovery-ready is roughly 27 seconds, and this suite already runs 5m46s on a
/// two-core CI runner, so a per-class fixture would multiply that by the number of classes.
/// </summary>
public sealed class KeycloakFixture : IAsyncLifetime
{
    private const string Realm = "shokunin";
    private KeycloakContainer? _container;

    public string Authority =>
        $"{(_container ?? throw new InvalidOperationException("KeycloakFixture is not initialized.")).GetBaseAddress().TrimEnd('/')}/realms/{Realm}";

    public async Task InitializeAsync()
    {
        _container = new KeycloakBuilder()
            .WithImage("quay.io/keycloak/keycloak:26.4")
            // Singular. `organizations` is rejected and the container exits with code 2.
            .WithEnvironment("KC_FEATURES", "organization")
            .WithResourceMapping(
                new System.IO.FileInfo(System.IO.Path.Combine(AppContext.BaseDirectory, "keycloak", "shokunin-realm.json")),
                "/opt/keycloak/data/import/")
            .WithCommand("--import-realm")
            .Build();

        await _container.StartAsync();
    }

    public Task DisposeAsync() => _container?.DisposeAsync().AsTask() ?? Task.CompletedTask;

    /// <summary>A client-credentials token for the service principal.</summary>
    public Task<string> ServiceTokenAsync(params string[] scopes) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "shokunin-svc",
            ["client_secret"] = "shokunin-svc-secret",
        }, scopes);

    /// <summary>
    /// A token standing in for a human principal. Uses the direct-grant flow because an
    /// authorization-code round trip needs a browser, and what the tests exercise is the token's
    /// shape rather than the flow that produced it.
    /// </summary>
    public Task<string> UserTokenAsync(params string[] scopes) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "shokunin-ui",
            ["username"] = "pm",
            ["password"] = "pm",
        }, scopes);

    /// <summary>
    /// The "scope" form field is added only when at least one scope is requested. Keycloak rejects an
    /// empty "scope" value with invalid_scope, so a caller wanting a plain authenticated token with no
    /// particular scope (this slice's default-deny tests, for example) must omit the field entirely
    /// rather than send an empty string.
    /// </summary>
    private Task<string> TokenAsync(Dictionary<string, string> form, string[] scopes)
    {
        if (scopes.Length > 0)
            form["scope"] = string.Join(' ', scopes);

        return TokenAsync(form);
    }

    private async Task<string> TokenAsync(Dictionary<string, string> form)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(
            $"{Authority}/protocol/openid-connect/token", new FormUrlEncodedContent(form));

        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Token request failed ({(int)response.StatusCode}): {body}");

        using var json = System.Text.Json.JsonDocument.Parse(body);
        return json.RootElement.GetProperty("access_token").GetString()!;
    }
}

/// <summary>Binds the fixture to every test class that needs a token, so one container serves all.</summary>
[CollectionDefinition(Name)]
public sealed class KeycloakCollection : ICollectionFixture<KeycloakFixture>
{
    public const string Name = "keycloak";
}
