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

/// <summary>
/// GET /v1/entities over the real HTTP surface. The cross-provider paging behavior is proven at the
/// port by EntityQueryContractTests; these facts prove the TRANSPORT contract on top of it -- the
/// cursor round-trip, the filter fingerprint, and the limit guard.
/// </summary>
[Collection(KeycloakCollection.Name)]
public class ListEntitiesTests(KeycloakFixture keycloak) : IAsyncLifetime
{
    private readonly SkeletonAppFactory _factory = new() { Authority = keycloak.Authority };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await ((IAsyncLifetime)_factory).InitializeAsync();
        _client = _factory.CreateAuthenticatedClient(await keycloak.ServiceTokenAsync(Scopes.All));
    }

    public Task DisposeAsync() => ((IAsyncLifetime)_factory).DisposeAsync();

    private sealed record Page(List<Item> Items, string? NextCursor);
    private sealed record Item(string Id, string EntityType, string State, string Status);

    [Fact]
    public async Task A_full_keyset_walk_over_http_returns_every_entity_exactly_once()
    {
        var ids = await SeedEntities(_client, count: 7);

        var walked = new List<string>();
        string? cursor = null;
        do
        {
            var url = cursor is null
                ? $"/v1/entities?limit=3&type=feature"
                : $"/v1/entities?limit=3&type=feature&cursor={cursor}";
            var page = await _client.GetFromJsonAsync<Page>(url);
            page.Should().NotBeNull();
            walked.AddRange(page!.Items.Select(i => i.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        walked.Should().OnlyHaveUniqueItems();
        walked.Where(ids.Contains).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task A_cursor_cannot_be_carried_into_a_different_filter()
    {
        await SeedEntities(_client, count: 4);

        var first = await _client.GetFromJsonAsync<Page>("/v1/entities?limit=2");
        first!.NextCursor.Should().NotBeNull();

        var response = await _client.GetAsync($"/v1/entities?limit=2&type=something-else&cursor={first.NextCursor}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_limit_above_the_maximum_is_rejected_rather_than_clamped()
    {
        // Rejected, not clamped: a silent clamp is how a client convinces itself it read the whole set.
        var response = await _client.GetAsync("/v1/entities?limit=1000");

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
        // Matches ListEntitiesEndpoint.Fingerprint for a request with no type, state, status, sort, or
        // order set.
        var forged = Cursor.Encode("||||", "2026-01-01T00:00:00", "abc");

        var response = await _client.GetAsync($"/v1/entities?cursor={forged}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_listing_does_not_carry_entity_data()
    {
        // Data is unbounded and would dominate a page, exactly as DefinitionSummary drops Text. It is
        // also JsonElement?, which generates as "void | null" in the TypeScript client.
        await SeedEntities(_client, count: 1);

        var raw = await _client.GetStringAsync("/v1/entities?limit=1");

        raw.Should().NotContain("\"data\"");
    }

    [Theory]
    [InlineData("sort=99")]
    [InlineData("order=99")]
    [InlineData("status=99")]
    public async Task A_numeric_enum_value_is_rejected(string query)
    {
        // Enum.TryParse ACCEPTS numeric strings, so without an Enum.IsDefined check "99" parses to an
        // undefined value that falls through every switch arm in the query adapters -- silently
        // reordering results or dropping a filter and returning a wrong answer as a 200. All three
        // parses are covered individually because a regression would realistically drop just one.
        var response = await _client.GetAsync($"/v1/entities?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_jmespath_filter_narrows_results_and_preserves_keyset_pagination()
    {
        await StatechartFixtures.PublishFeatureChartAndStubs(_client, _factory.Services);
        var tag = "FLT-" + Guid.NewGuid().ToString("N")[..8];
        var highIds = new List<string>();

        for (var i = 0; i < 6; i++)
        {
            var id = $"{tag}-{i}";
            var risk = i % 2 == 0 ? "high" : "low";
            var res = await _client.PostAsJsonAsync("/v1/entities", new
            {
                id,
                definitionId = "feature-statechart",
                data = new { title = tag, riskLevel = risk },
            });
            res.IsSuccessStatusCode.Should().BeTrue();
            if (risk == "high") highIds.Add(id);
        }

        var filter = Uri.EscapeDataString($"title == '{tag}' && riskLevel == 'high'");
        var walked = new List<string>();
        string? cursor = null;
        do
        {
            var url = cursor is null
                ? $"/v1/entities?limit=2&filter={filter}"
                : $"/v1/entities?limit=2&filter={filter}&cursor={cursor}";
            var page = await _client.GetFromJsonAsync<Page>(url);
            page.Should().NotBeNull();
            walked.AddRange(page!.Items.Select(i => i.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        walked.Should().OnlyHaveUniqueItems();
        walked.Should().BeEquivalentTo(highIds);
    }

    [Fact]
    public async Task A_cursor_cannot_be_carried_across_different_jmespath_filters()
    {
        await StatechartFixtures.PublishFeatureChartAndStubs(_client, _factory.Services);
        var tag = "CUR-" + Guid.NewGuid().ToString("N")[..8];
        for (var i = 0; i < 3; i++)
        {
            var res = await _client.PostAsJsonAsync("/v1/entities", new
            {
                id = $"{tag}-{i}",
                definitionId = "feature-statechart",
                data = new { title = tag, riskLevel = "high" },
            });
            res.IsSuccessStatusCode.Should().BeTrue();
        }

        var f1 = Uri.EscapeDataString($"title == '{tag}' && riskLevel == 'high'");
        var f2 = Uri.EscapeDataString($"title == '{tag}' && riskLevel == 'low'");

        var first = await _client.GetFromJsonAsync<Page>($"/v1/entities?limit=1&filter={f1}");
        first!.NextCursor.Should().NotBeNull();

        var wrongFilter = await _client.GetAsync($"/v1/entities?limit=1&filter={f2}&cursor={first.NextCursor}");
        wrongFilter.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var noFilter = await _client.GetAsync($"/v1/entities?limit=1&cursor={first.NextCursor}");
        noFilter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Fields_projects_only_the_requested_data_fields_into_list_items()
    {
        await StatechartFixtures.PublishFeatureChartAndStubs(_client, _factory.Services);
        var id = "PROJ-" + Guid.NewGuid().ToString("N")[..8];
        var created = await _client.PostAsJsonAsync("/v1/entities", new
        {
            id,
            definitionId = "feature-statechart",
            data = new { title = id, riskLevel = "medium", extra = "secret" },
        });
        created.IsSuccessStatusCode.Should().BeTrue();

        var filter = Uri.EscapeDataString($"title == '{id}'");
        var doc = await _client.GetFromJsonAsync<System.Text.Json.JsonElement>(
            $"/v1/entities?filter={filter}&fields=riskLevel");

        var items = doc.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        var data = items[0].GetProperty("data");
        data.GetProperty("riskLevel").GetString().Should().Be("medium");
        data.TryGetProperty("title", out _).Should().BeFalse("unrequested fields must not be projected");
        data.TryGetProperty("extra", out _).Should().BeFalse("unrequested fields must not be projected");
    }

    [Theory]
    [InlineData("filter=bad[[[")]
    [InlineData("fields=a,,b")]
    [InlineData("fields=bad[[[")]
    public async Task Invalid_filter_or_fields_syntax_is_rejected_with_400(string query)
    {
        var response = await _client.GetAsync($"/v1/entities?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// Publishes the feature statechart (idempotent: a repeat publish of identical content is a
    /// content-hash match, not a conflict) and creates <paramref name="count"/> entities over HTTP,
    /// each under a fresh id so this fact's rows are distinguishable from any other fact's rows in this
    /// class instance's own database.  Does NOT write to the store directly -- these facts are about
    /// the HTTP surface, and seeding underneath it would let a transport defect pass unnoticed.
    /// </summary>
    private async Task<List<string>> SeedEntities(HttpClient client, int count)
    {
        await StatechartFixtures.PublishFeatureChartAndStubs(client, _factory.Services);

        var prefix = Guid.NewGuid().ToString("N")[..8];
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var id = $"LIST-{prefix}-{i}";
            var created = await client.PostAsJsonAsync("/v1/entities", new
            {
                id,
                definitionId = "feature-statechart",
                data = new { title = "listing", riskLevel = "low" },
            });
            created.IsSuccessStatusCode.Should().BeTrue();
            ids.Add(id);
        }

        return ids;
    }
}
