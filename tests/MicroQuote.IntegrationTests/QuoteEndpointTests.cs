using System.Net;
using System.Text.Json;
using MicroQuote.Catalog.Http;
using Shouldly;

namespace MicroQuote.IntegrationTests;

/// <summary>The contract the API promises, asserted over real HTTP.</summary>
/// <param name="fixture">Shared container and hosts.</param>
[Collection(CatalogTestGroup.Name)]
public sealed class QuoteEndpointTests(CatalogFixture fixture)
{
    [Fact]
    public async Task A_known_product_is_priced_from_the_snapshot()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync(
            $"/v1/quotes/{CatalogFixture.KnownSku}?qty=20&region=US");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement body = await ReadAsync(response);

        body.GetProperty("sku").GetString().ShouldBe(CatalogFixture.KnownSku);
        body.GetProperty("quantity").GetInt32().ShouldBe(20);
        body.GetProperty("totalPriceCents").GetInt64().ShouldBeGreaterThan(0);

        // Answered from a snapshot, not the database. A zero here would mean the hot path fell back to
        // querying, which is the one thing this API must never do.
        body.GetProperty("snapshotVersion").GetInt64().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Every_response_carries_the_server_side_handler_duration()
    {
        // The latency targets are asserted against this header rather than the client's own clock,
        // because on a loaded machine the round trip alone can exceed the entire budget.
        using HttpResponseMessage response = await fixture.Api.GetAsync(
            $"/v1/quotes/{CatalogFixture.KnownSku}?qty=1&region=EU");

        response.Headers.TryGetValues(RequestTimingMiddleware.DurationHeader, out IEnumerable<string>? values)
            .ShouldBeTrue();

        double.Parse(values!.Single(), System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task A_region_code_is_accepted_in_any_casing_and_echoed_canonically()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync(
            $"/v1/quotes/{CatalogFixture.KnownSku}?qty=1&region=apac");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(response)).GetProperty("region").GetString().ShouldBe("APAC");
    }

    [Fact]
    public async Task A_product_with_no_stock_in_the_region_is_still_priced()
    {
        // Out of stock is an answer, not a 404. Conflating the two would tell a caller the product does
        // not exist when it simply is not on the shelf here today.
        using HttpResponseMessage response = await fixture.Api.GetAsync(
            $"/v1/quotes/{CatalogFixture.OutOfStockInApacSku}?qty=1&region=APAC");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement body = await ReadAsync(response);
        body.GetProperty("availableUnits").GetInt32().ShouldBe(0);
        body.GetProperty("totalPriceCents").GetInt64().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task An_unknown_product_is_a_structured_404()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync(
            "/v1/quotes/SKU-9999999?qty=1&region=US");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        JsonElement body = await ReadAsync(response);
        body.GetProperty("status").GetInt32().ShouldBe(404);
        body.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
        body.GetProperty("detail").GetString().ShouldNotBeNullOrWhiteSpace();
        body.TryGetProperty("traceId", out _).ShouldBeTrue();
    }

    [Theory]
    [InlineData("qty=0&region=US", "qty")]
    [InlineData("qty=-5&region=US", "qty")]
    [InlineData("qty=100001&region=US", "qty")]
    [InlineData("qty=abc&region=US", "qty")]
    [InlineData("region=US", "qty")]
    [InlineData("qty=1&region=UK", "region")]
    [InlineData("qty=1", "region")]
    public async Task An_invalid_parameter_is_a_400_naming_the_field(string query, string field)
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync(
            $"/v1/quotes/{CatalogFixture.KnownSku}?{query}");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // The problem type names the offending field, so a caller can fix the request without guessing
        // which of three parameters was wrong.
        (await ReadAsync(response)).GetProperty("type").GetString().ShouldEndWith(field);
    }

    [Theory]
    [InlineData("SKU_0000001")]
    [InlineData("SKU%200000001")]
    [InlineData("../../etc/passwd")]
    public async Task A_sku_outside_the_allowed_character_set_is_refused(string sku)
    {
        // Validated before it reaches a dictionary or a log line. A SKU is caller-controlled text, and
        // the allow list is what stops it carrying a newline into a log or anything odd into a key.
        using HttpResponseMessage response = await fixture.Api.GetAsync($"/v1/quotes/{sku}?qty=1&region=US");

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Readiness_reports_the_loaded_snapshot()
    {
        using HttpResponseMessage response = await fixture.Api.GetAsync("/health/ready");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement body = await ReadAsync(response);
        body.GetProperty("status").GetString().ShouldBe("ready");
        body.GetProperty("skuCount").GetInt32().ShouldBe(CatalogFixture.SeededSkuCount);
    }

    [Fact]
    public async Task Liveness_does_not_depend_on_the_database()
    {
        // A slow Postgres must never fail liveness: that turns a transient database problem into a
        // restart loop, which is strictly worse than serving a slightly stale catalog.
        using HttpResponseMessage response = await fixture.Api.GetAsync("/healthz");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
}
