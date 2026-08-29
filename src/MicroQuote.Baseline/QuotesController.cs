using System.Diagnostics;
using MicroQuote.Catalog;
using Microsoft.AspNetCore.Mvc;

namespace MicroQuote.Baseline;

/// <summary>
/// The comparison this project exists to make: the same quote, written the ordinary way.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here is sabotaged. It is an <c>[ApiController]</c> with attribute routing, model binding,
/// <c>ActionResult</c> return values, the framework's reflection-based JSON serializer, and a database
/// query per request. That is what a competent team ships when nobody has asked for a latency budget, and
/// it is only a fair baseline if it stays that way. A strawman would make the numbers meaningless.
/// </para>
/// <para>
/// The arithmetic is the identical <see cref="QuoteCalculator"/> the optimized API calls, so the two
/// produce the same prices and the comparison is about transport and serialization rather than about two
/// implementations that quietly disagree.
/// </para>
/// </remarks>
[ApiController]
[Route("v1/quotes")]
public sealed class QuotesController(CatalogRepository repository) : ControllerBase
{
    private const int MaxSkuLength = 64;

    /// <summary>Prices a quantity of one product in one region.</summary>
    /// <param name="sku">Product identifier.</param>
    /// <param name="qty">Units wanted.</param>
    /// <param name="region">Destination region.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("{sku}")]
    [ProducesResponseType<Quote>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Quote>> GetAsync(
        string sku,
        [FromQuery] int qty,
        [FromQuery] string region,
        CancellationToken cancellationToken)
    {
        sku = sku?.Trim() ?? string.Empty;

        if (!IsAllowedSku(sku))
        {
            return Problem(
                detail: $"Must be 1 to {MaxSkuLength} characters of letters, digits or hyphens.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request",
                type: "https://microquote.dev/problems/sku");
        }

        if (qty <= 0 || qty > QuoteCalculator.MaxQuantity)
        {
            return Problem(
                detail: $"Must be a whole number between 1 and {QuoteCalculator.MaxQuantity}.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request",
                type: "https://microquote.dev/problems/qty");
        }

        if (!Regions.TryParse(region, out Region parsedRegion))
        {
            return Problem(
                detail: $"Must be one of {string.Join(", ", Regions.Names.ToArray())}.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request",
                type: "https://microquote.dev/problems/region");
        }

        // The database call this project's whole point is to remove from the hot path. One round trip,
        // one command, one reader, and two JSON columns parsed again for a product whose data has not
        // changed since the last thousand requests asked for it.
        SkuRecord? record = await repository.FindAsync(sku, cancellationToken);

        if (record is null)
        {
            return Problem(
                detail: "No product with that identifier exists.",
                statusCode: StatusCodes.Status404NotFound,
                title: "Unknown SKU",
                type: "https://microquote.dev/problems/sku-not-found");
        }

        // Snapshot version is zero here because this path has no snapshot: it reads whatever the database
        // says right now. That, and the per-request trace id, are the only two fields the parity test
        // excludes, and both describe how the answer was produced rather than what it is.
        return Ok(QuoteCalculator.Calculate(record, qty, parsedRegion, snapshotVersion: 0, Activity.Current?.Id));
    }

    private static bool IsAllowedSku(string sku) =>
        sku.Length is > 0 and <= MaxSkuLength
        && sku.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-');
}
