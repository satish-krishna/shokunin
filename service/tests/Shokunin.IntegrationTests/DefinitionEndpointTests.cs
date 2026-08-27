using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.SharedKernel;
using Shokunin.Web;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>The catalog's HTTP surface end to end through the real host: real Postgres, real schema
/// initializers, real module discovery. No polling and no background work, so nothing here needs
/// TestTimeouts treatment — every assertion is on a completed response.</summary>
[Collection(KeycloakCollection.Name)]
public class DefinitionEndpointTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
    }

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    private const string Statechart = """
        {"version":1,"entityType":"ticket","initial":"open","states":{"open":{"on":{}}}}
        """;

    private static object PublishBody(string id, string text, string kind = "Statechart") =>
        new { id, kind, text };

    [Fact]
    public async Task Publishing_a_new_definition_returns_201_with_a_location()
    {
        var response = await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-new", Statechart));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.Location!.ToString().Should().Be("/v1/definitions/ep-new/versions/1");

        var body = await response.Content.ReadFromJsonAsync<DefinitionPayload>();
        body!.Version.Should().Be(1);
        body.Status.Should().Be("Active");
        body.Text.Should().Be(Statechart);
    }

    [Fact]
    public async Task Republishing_identical_content_returns_200_with_the_existing_version()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-idempotent", Statechart));
        var second = await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-idempotent", Statechart));

        second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await second.Content.ReadFromJsonAsync<DefinitionPayload>())!.Version.Should().Be(1);
    }

    [Fact]
    public async Task An_unloadable_definition_is_rejected_with_400()
    {
        var response = await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-broken", "{ not json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_unknown_kind_is_rejected_with_400()
    {
        var response = await _client.PostAsJsonAsync(
            "/v1/definitions", PublishBody("ep-kind", Statechart, "Interpretive Dance"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// Enum.TryParse accepts numeric strings, so "99" parses to an undefined enum value that would
    /// then silently drop or mis-apply a filter and return a wrong answer as a 200 instead of a 400.
    /// One InlineData per parameter, because a regression realistically drops the IsDefined check on
    /// just one of the three parses in ListDefinitionsEndpoint, not all of them at once.
    /// </summary>
    [Theory]
    [InlineData("type")]
    [InlineData("sort")]
    [InlineData("order")]
    public async Task A_numeric_string_for_an_enum_query_parameter_is_rejected_with_400(string parameterName)
    {
        var response = await _client.GetAsync($"/v1/definitions?{parameterName}=99");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Listing_returns_the_latest_version_of_each_id()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-list", Statechart));
        await _client.PostAsJsonAsync(
            "/v1/definitions",
            PublishBody("ep-list", """{"version":1,"entityType":"ticket","initial":"open","states":{"open":{"on":{}},"shut":{"on":{}}}}"""));

        var listed = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions");

        listed!.Items.Should().Contain(d => d.Id == "ep-list" && d.Version == 2);
        listed.Items.Should().NotContain(d => d.Id == "ep-list" && d.Version == 1);
    }

    [Fact]
    public async Task Reading_the_latest_version_returns_its_full_text()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-latest", Statechart));

        var body = await _client.GetFromJsonAsync<DefinitionPayload>("/v1/definitions/ep-latest");

        body!.Version.Should().Be(1);
        body.Text.Should().Be(Statechart);
    }

    [Fact]
    public async Task Reading_an_unknown_definition_returns_404()
    {
        var response = await _client.GetAsync("/v1/definitions/no-such-definition");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_deprecated_version_disappears_from_the_listing_but_stays_readable()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-deprecate", Statechart));

        var deleted = await _client.DeleteAsync("/v1/definitions/ep-deprecate/versions/1");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);

        var listed = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions");
        listed!.Items.Should().NotContain(d => d.Id == "ep-deprecate");

        var pinned = await _client.GetFromJsonAsync<DefinitionPayload>("/v1/definitions/ep-deprecate/versions/1");
        pinned!.Text.Should().Be(Statechart, "an entity pinned to a deprecated version must keep resolving");
        pinned.Status.Should().Be("Deprecated");
    }

    [Fact]
    public async Task Deprecating_an_unknown_version_returns_404()
    {
        var response = await _client.DeleteAsync("/v1/definitions/ep-absent/versions/9");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Deprecating_twice_is_idempotent()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-twice", Statechart));

        await _client.DeleteAsync("/v1/definitions/ep-twice/versions/1");
        var again = await _client.DeleteAsync("/v1/definitions/ep-twice/versions/1");

        again.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Listing_can_include_deprecated_versions_and_filter_by_kind()
    {
        await _client.PostAsJsonAsync("/v1/definitions", PublishBody("ep-filter", Statechart));
        await _client.DeleteAsync("/v1/definitions/ep-filter/versions/1");

        var included = await _client.GetFromJsonAsync<ListPayload>(
            "/v1/definitions?includeDeprecated=true&type=Statechart");

        included!.Items.Should().Contain(d => d.Id == "ep-filter" && d.Status == "Deprecated");
    }

    /// <summary>
    /// Proves the cursor round-trip for /v1/definitions the same way ListEntitiesTests proves it for
    /// /v1/entities. Nothing structurally forces the two endpoints to agree on Cursor.Encode's argument
    /// order or on what belongs in the fingerprint (ADR-0034's "accepted cost"), so this endpoint needs
    /// its own walk, not a shared one.
    /// </summary>
    [Fact]
    public async Task A_full_keyset_walk_over_http_returns_every_definition_exactly_once()
    {
        var prefix = Guid.NewGuid().ToString("N")[..8];
        var ids = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var id = $"walk-{prefix}-{i}";
            var response = await _client.PostAsJsonAsync("/v1/definitions", PublishBody(id, Statechart));
            response.IsSuccessStatusCode.Should().BeTrue();
            ids.Add(id);
        }

        var walked = new List<string>();
        string? cursor = null;
        do
        {
            var url = cursor is null
                ? "/v1/definitions?limit=3"
                : $"/v1/definitions?limit=3&cursor={cursor}";
            var page = await _client.GetFromJsonAsync<ListPayload>(url);
            page.Should().NotBeNull();
            walked.AddRange(page!.Items.Select(d => d.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        walked.Should().OnlyHaveUniqueItems();
        walked.Where(ids.Contains).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task A_definitions_cursor_cannot_be_carried_into_a_different_filter()
    {
        for (var i = 0; i < 4; i++)
        {
            var response = await _client.PostAsJsonAsync(
                "/v1/definitions", PublishBody($"filter-carry-{i}", Statechart));
            response.IsSuccessStatusCode.Should().BeTrue();
        }

        var first = await _client.GetFromJsonAsync<ListPayload>("/v1/definitions?limit=2");
        first!.NextCursor.Should().NotBeNull();

        var response2 = await _client.GetAsync(
            $"/v1/definitions?limit=2&type=Workflow&cursor={first.NextCursor}");

        response2.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_definitions_limit_above_the_maximum_is_rejected_rather_than_clamped()
    {
        // Rejected, not clamped: a silent clamp is how a client convinces itself it read the whole
        // catalog.
        var response = await _client.GetAsync("/v1/definitions?limit=1000");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// A forged cursor's timestamp must be rejected for carrying anything but DateTimeKind.Utc, not
    /// merely for being unparseable. Built with Cursor.Encode so it passes the fingerprint check and
    /// genuinely reaches the Kind check -- a cursor rejected earlier for a fingerprint mismatch would
    /// prove nothing about this guard. Kind.Unspecified (no 'Z', no offset) is a 500 on Postgres
    /// (Npgsql refuses a non-UTC DateTime for timestamptz) and a silently wrong page on Mongo (the
    /// driver coerces it through ToUniversalTime); this fact pins both providers to the same 400.
    /// </summary>
    [Fact]
    public async Task A_cursor_with_a_non_UTC_timestamp_is_rejected_as_malformed()
    {
        // Matches ListDefinitionsEndpoint.Fingerprint for a request with no kind, includeDeprecated,
        // name, sort, or order set.
        var forged = Cursor.Encode("||||", "2026-01-01T00:00:00", "abc");

        var response = await _client.GetAsync($"/v1/definitions?cursor={forged}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private sealed class DefinitionPayload
    {
        public string Id { get; set; } = "";
        public int Version { get; set; }
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public string ContentHash { get; set; } = "";
        public string Status { get; set; } = "";
        public string? CreatedBy { get; set; }
    }

    private sealed class ListPayload
    {
        public DefinitionPayload[] Items { get; set; } = [];
        public string? NextCursor { get; set; }
    }
}
