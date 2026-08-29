using System.Net;
using System.Text.Json;
using Shouldly;

namespace MicroQuote.IntegrationTests;

/// <summary>
/// The two APIs must answer the same question the same way.
/// </summary>
/// <remarks>
/// <para>
/// Everything this project claims rests on the two implementations being comparable. If the optimized
/// path were faster because it quietly computed something simpler, every number in the README would be
/// meaningless. So the same requests go to both and the priced fields are compared exactly.
/// </para>
/// <para>
/// Two fields are excluded, and both describe how the answer was produced rather than what it is. The
/// trace id is per-request by definition. The snapshot version is zero on the baseline because the
/// baseline has no snapshot: it queries the database on every request, which is the entire difference the
/// comparison exists to measure.
/// </para>
/// </remarks>
/// <param name="fixture">Shared container and hosts.</param>
[Collection(CatalogTestGroup.Name)]
public sealed class BaselineParityTests(CatalogFixture fixture)
{
    private static readonly string[] PricedFields =
    [
        "sku",
        "region",
        "currency",
        "quantity",
        "unitPriceCents",
        "quantityTierDiscountBp",
        "discountCents",
        "taxCents",
        "totalPriceCents",
        "availableUnits",
    ];

    [Theory]
    // Across all three discount-schedule shapes the seed produces, both sides of every tier boundary,
    // all three regions, and the extremes of the allowed quantity range.
    [InlineData("SKU-0000001", 1, "US")]
    [InlineData("SKU-0000001", 9, "US")]
    [InlineData("SKU-0000001", 10, "EU")]
    [InlineData("SKU-0000002", 25, "US")]
    [InlineData("SKU-0000002", 24, "APAC")]
    [InlineData("SKU-0000003", 100, "US")]
    [InlineData("SKU-0000003", 1, "APAC")]
    [InlineData("SKU-0000004", 250, "EU")]
    [InlineData("SKU-0000005", 1000, "US")]
    [InlineData("SKU-0000123", 99, "EU")]
    [InlineData("SKU-0100000", 100_000, "US")]
    [InlineData("SKU-0199999", 1, "APAC")]
    public async Task Both_APIs_price_the_same_request_identically(string sku, int quantity, string region)
    {
        string url = $"/v1/quotes/{sku}?qty={quantity}&region={region}";

        using HttpResponseMessage optimized = await fixture.Api.GetAsync(url);
        using HttpResponseMessage naive = await fixture.Baseline.GetAsync(url);

        optimized.StatusCode.ShouldBe(HttpStatusCode.OK);
        naive.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement fast = await ParseAsync(optimized);
        JsonElement slow = await ParseAsync(naive);

        foreach (string field in PricedFields)
        {
            fast.GetProperty(field).ToString()
                .ShouldBe(slow.GetProperty(field).ToString(), $"field '{field}' diverged");
        }
    }

    [Theory]
    [InlineData("SKU-9999999", 1, "US", HttpStatusCode.NotFound)]
    [InlineData("SKU-0000001", 0, "US", HttpStatusCode.BadRequest)]
    [InlineData("SKU-0000001", 1, "UK", HttpStatusCode.BadRequest)]
    public async Task Both_APIs_reject_the_same_requests(
        string sku,
        int quantity,
        string region,
        HttpStatusCode expected)
    {
        string url = $"/v1/quotes/{sku}?qty={quantity}&region={region}";

        using HttpResponseMessage optimized = await fixture.Api.GetAsync(url);
        using HttpResponseMessage naive = await fixture.Baseline.GetAsync(url);

        optimized.StatusCode.ShouldBe(expected);
        naive.StatusCode.ShouldBe(expected);
    }

    private static async Task<JsonElement> ParseAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
}
