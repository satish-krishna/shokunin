using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Shokunin.Web;
using Xunit;

namespace Shokunin.IntegrationTests;

/// <summary>
/// GET /v1/entities over the real HTTP surface. The cross-provider paging behavior is proven at the
/// port by EntityQueryContractTests; these facts prove the TRANSPORT contract on top of it -- the
/// cursor round-trip, the filter fingerprint, and the limit guard.
/// </summary>
public class ListEntitiesTests(SkeletonAppFactory factory) : IClassFixture<SkeletonAppFactory>
{
    private sealed record Page(List<Item> Items, string? NextCursor);
    private sealed record Item(string Id, string EntityType, string State, string Status);

    [Fact]
    public async Task A_full_keyset_walk_over_http_returns_every_entity_exactly_once()
    {
        var client = factory.CreateClient();
        var ids = await SeedEntities(client, count: 7);

        var walked = new List<string>();
        string? cursor = null;
        do
        {
            var url = cursor is null
                ? $"/v1/entities?limit=3&type=feature"
                : $"/v1/entities?limit=3&type=feature&cursor={cursor}";
            var page = await client.GetFromJsonAsync<Page>(url);
            page.Should().NotBeNull();
            walked.AddRange(page!.Items.Select(i => i.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        // Uniqueness is asserted over the UNFILTERED walk on purpose. This suite shares one
        // SkeletonAppFactory and therefore one database, so a walk sees rows seeded by sibling facts
        // too. Filtering those out before this assertion would drop a duplicated foreign row on both
        // of its appearances and hide exactly the page-boundary duplication this fact exists to catch.
        walked.Should().OnlyHaveUniqueItems();

        // Completeness is scoped to this fact's own rows, because the sibling-seeded ones are not
        // this fact's to account for.
        walked.Where(ids.Contains).Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task A_cursor_cannot_be_carried_into_a_different_filter()
    {
        var client = factory.CreateClient();
        await SeedEntities(client, count: 4);

        var first = await client.GetFromJsonAsync<Page>("/v1/entities?limit=2");
        first!.NextCursor.Should().NotBeNull();

        var response = await client.GetAsync($"/v1/entities?limit=2&type=something-else&cursor={first.NextCursor}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_limit_above_the_maximum_is_rejected_rather_than_clamped()
    {
        // Rejected, not clamped: a silent clamp is how a client convinces itself it read the whole set.
        var response = await factory.CreateClient().GetAsync("/v1/entities?limit=1000");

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

        var response = await factory.CreateClient().GetAsync($"/v1/entities?cursor={forged}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_listing_does_not_carry_entity_data()
    {
        // Data is unbounded and would dominate a page, exactly as DefinitionSummary drops Text. It is
        // also JsonElement?, which generates as "void | null" in the TypeScript client.
        var client = factory.CreateClient();
        await SeedEntities(client, count: 1);

        var raw = await client.GetStringAsync("/v1/entities?limit=1");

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
        var response = await factory.CreateClient().GetAsync($"/v1/entities?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// Publishes the feature statechart (idempotent: a repeat publish of identical content is a
    /// content-hash match, not a conflict) and creates <paramref name="count"/> entities over HTTP,
    /// each under a fresh id so this fact's rows are distinguishable from any other fact's rows in the
    /// class-shared database. Does NOT write to the store directly -- these facts are about the HTTP
    /// surface, and seeding underneath it would let a transport defect pass unnoticed.
    /// </summary>
    private async Task<List<string>> SeedEntities(HttpClient client, int count)
    {
        await StatechartFixtures.PublishFeatureChartAndStubs(client, factory.Services);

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
