using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MicroQuote.Api.Http;
using MicroQuote.Api.Serialization;
using MicroQuote.Catalog;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Primitives;

namespace MicroQuote.Api.Endpoints;

/// <summary>
/// The hot path, and the three endpoints around it.
/// </summary>
/// <remarks>
/// <para>
/// The quote handler takes <see cref="HttpContext"/> and reads its own inputs rather than declaring
/// parameters. That is deliberate and it is the point of the project: parameter binding, even the
/// generated kind, produces a bound value per parameter, and the framework's JSON result type serializes
/// through options resolved at call time. Reading three values out of the request and writing the response
/// by hand removes both. Everything off the hot path uses ordinary minimal-API conventions, because there
/// is nothing to buy there.
/// </para>
/// <para>
/// Nothing in this handler awaits anything but the final flush. There is no database call, no lock, and no
/// asynchronous work: the answer is a dictionary lookup and some integer arithmetic against an in-memory
/// snapshot.
/// </para>
/// </remarks>
public static class QuoteEndpoints
{
    /// <summary>Name of the output-cache policy applied to the quote route.</summary>
    public const string CachePolicy = "quote";

    /// <summary>Tag evicted whenever the catalog is reloaded.</summary>
    public const string CacheTag = "catalog";

    private const int MaxSkuLength = 64;

    /// <summary>Maps every route the API serves.</summary>
    /// <param name="routes">Route builder.</param>
    public static IEndpointRouteBuilder MapQuoteEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/v1/quotes/{sku}", GetQuoteAsync)
            .CacheOutput(CachePolicy)
            .WithName("GetQuote")
            .WithTags("Quotes")
            .WithDocumentation(
                "Price a quantity of a product for a region",
                "Answers from an in-memory catalog snapshot, refreshed every 15 seconds. Read-your-writes "
                + "is not offered: a price corrected in the database becomes visible within one refresh "
                + "interval, or immediately after a catalog reload. All money is an integer count of "
                + "cents and all rates are basis points, so results are exact and reproducible.")
            .Produces<Quote>(StatusCodes.Status200OK, "application/json")
            .Produces<ApiError>(StatusCodes.Status400BadRequest, "application/json")
            .Produces<ApiError>(StatusCodes.Status404NotFound, "application/json")
            .Produces<ApiError>(StatusCodes.Status503ServiceUnavailable, "application/json");

        routes.MapGet("/healthz", static () => Results.Ok())
            .WithName("Liveness")
            .WithTags("Health")
            .WithDocumentation(
                "Liveness",
                "Returns 200 while the process is running. Deliberately checks no dependency: a slow "
                + "database must never fail liveness, because that turns a transient outage into a "
                + "restart loop.")
            .Produces(StatusCodes.Status200OK);

        routes.MapGet("/health/ready", GetReadinessAsync)
            .WithName("Readiness")
            .WithTags("Health")
            .WithDocumentation(
                "Readiness",
                "Returns 200 once at least one catalog load has succeeded, and 503 before that. Reflects "
                + "'has ever loaded' rather than 'loaded recently', so a transient database outage does "
                + "not pull a healthy instance serving a slightly stale catalog out of rotation.")
            .Produces<ReadinessResponse>(StatusCodes.Status200OK, "application/json")
            .Produces<ReadinessResponse>(StatusCodes.Status503ServiceUnavailable, "application/json");

        routes.MapPost("/internal/catalog/reload", ReloadAsync)
            .WithName("ReloadCatalog")
            .WithTags("Catalog")
            .WithDocumentation(
                "Rebuild the catalog snapshot now",
                "Blocks until a new snapshot is built and published, then evicts the output cache. "
                + "Concurrent calls are coalesced so two scans never run at once. The response reports "
                + "both the previous and the new version, so a caller can confirm a swap actually "
                + "happened rather than silently doing nothing.")
            .Produces<ReloadResponse>(StatusCodes.Status200OK, "application/json");

        return routes;
    }

    /// <summary>
    /// Maps an endpoint that always throws, so the unhandled-error contract can be exercised.
    /// </summary>
    /// <remarks>
    /// Behind a configuration flag and off by default. Every other error response in this API is asserted
    /// by a test; without something that genuinely throws, the one path that matters most when it is hit
    /// would be the only one nobody had ever run.
    /// </remarks>
    /// <param name="routes">Route builder.</param>
    public static IEndpointRouteBuilder MapFaultEndpoint(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/internal/fault", static IResult () =>
                throw new InvalidOperationException("Deliberate fault, for exercising the error contract."))
            .WithName("Fault")
            .WithTags("Catalog")
            .ExcludeFromDescription();

        return routes;
    }

    private static ValueTask GetQuoteAsync(HttpContext context)
    {
        // Tells the telemetry middleware the output cache did not answer this one. Set before anything
        // can fail, so a 400 is still reported as a miss rather than looking like a cache hit.
        context.Items[OutputCacheObservabilityMiddleware.HandlerRanKey] = true;

        ObjectPool<Utf8JsonWriter> writers = context.RequestServices
            .GetRequiredService<ObjectPool<Utf8JsonWriter>>();

        CatalogMetrics metrics = context.RequestServices.GetRequiredService<CatalogMetrics>();

        // The route value is already a string the router produced, so this costs nothing. Trimming is a
        // slice rather than a new string, because the lookup takes a span.
        ReadOnlySpan<char> sku = ((string?)context.Request.RouteValues["sku"]).AsSpan().Trim();

        if (!IsAllowedSku(sku))
        {
            // Validated before it reaches a dictionary or a log line. A SKU is caller-controlled text, and
            // the allow list is what keeps it from carrying newlines into a log or anything odd into a key.
            return Fail(context, writers, metrics, StatusCodes.Status400BadRequest, "sku",
                $"Must be 1 to {MaxSkuLength} characters of letters, digits or hyphens.");
        }

        if (!TryReadQuantity(context.Request.Query["qty"], out int quantity))
        {
            return Fail(context, writers, metrics, StatusCodes.Status400BadRequest, "qty",
                $"Must be a whole number between 1 and {QuoteCalculator.MaxQuantity}.");
        }

        if (!Regions.TryParse(context.Request.Query["region"].ToString(), out Region region))
        {
            return Fail(context, writers, metrics, StatusCodes.Status400BadRequest, "region",
                $"Must be one of {string.Join(", ", Regions.Names.ToArray())}.");
        }

        CatalogSnapshot? snapshot = context.RequestServices
            .GetRequiredService<CatalogSnapshotStore>()
            .Current;

        if (snapshot is null)
        {
            return Fail(context, writers, metrics, StatusCodes.Status503ServiceUnavailable, "catalog",
                "The catalog has not finished loading yet.");
        }

        if (!snapshot.TryGetSku(sku, out SkuRecord? record))
        {
            metrics.RecordRequest("not-found");

            return ResponseWriter.WriteJsonAsync(
                context,
                writers,
                new ApiError(
                    "https://microquote.dev/problems/sku-not-found",
                    "Unknown SKU",
                    StatusCodes.Status404NotFound,
                    "No product with that identifier is in the current catalog snapshot.",
                    Activity.Current?.Id),
                QuoteJsonContext.Default.ApiError,
                StatusCodes.Status404NotFound);
        }

        // Zero availability is a priced answer, not an error. Conflating "we do not sell this" with "we
        // are out of it" is the mistake this branch does not make.
        Quote quote = QuoteCalculator.Calculate(
            record,
            quantity,
            region,
            snapshot.Version,
            Activity.Current?.Id);

        metrics.RecordRequest("computed");

        return ResponseWriter.WriteJsonAsync(context, writers, quote, QuoteJsonContext.Default.Quote);
    }

    private static async Task<IResult> GetReadinessAsync(
        CatalogSnapshotStore store,
        TimeProvider timeProvider)
    {
        await Task.CompletedTask;

        CatalogSnapshot? snapshot = store.Current;

        if (snapshot is null)
        {
            return Results.Json(
                new ReadinessResponse("not-ready", 0, 0, 0),
                QuoteJsonContext.Default.ReadinessResponse,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Json(
            new ReadinessResponse(
                "ready",
                snapshot.Version,
                (timeProvider.GetUtcNow() - snapshot.LoadedAt).TotalSeconds,
                snapshot.Skus.Count),
            QuoteJsonContext.Default.ReadinessResponse);
    }

    private static async Task<IResult> ReloadAsync(
        CatalogRefresher refresher,
        IOutputCacheStore cache,
        CancellationToken cancellationToken)
    {
        ReloadResult result = await refresher.ReloadAsync(cancellationToken);

        // Evicted after the swap, never before. Clearing the cache first would leave a window in which a
        // request could recompute from the old snapshot and cache that answer as if it were the new one.
        await cache.EvictByTagAsync(CacheTag, cancellationToken);

        return Results.Json(
            new ReloadResponse(
                result.PreviousVersion,
                result.NewVersion,
                result.SkuCount,
                result.RowsSkipped,
                result.Duration.TotalMilliseconds),
            QuoteJsonContext.Default.ReloadResponse);
    }

    private static ValueTask Fail(
        HttpContext context,
        ObjectPool<Utf8JsonWriter> writers,
        CatalogMetrics metrics,
        int status,
        string field,
        string detail)
    {
        metrics.RecordRequest(status == StatusCodes.Status400BadRequest ? "invalid" : "unavailable");

        return ResponseWriter.WriteJsonAsync(
            context,
            writers,
            new ApiError(
                $"https://microquote.dev/problems/{field}",
                status == StatusCodes.Status400BadRequest ? "Invalid request" : "Not ready",
                status,
                detail,
                Activity.Current?.Id),
            QuoteJsonContext.Default.ApiError,
            status);
    }

    private static bool IsAllowedSku(ReadOnlySpan<char> sku)
    {
        if (sku.Length is 0 or > MaxSkuLength)
        {
            return false;
        }

        foreach (char character in sku)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadQuantity(StringValues raw, out int quantity)
    {
        quantity = 0;

        // A single query value is handed back as the string the parser already produced, so this reads it
        // without building a new one.
        string? value = raw.Count == 1 ? raw[0] : null;

        return value is not null
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out quantity)
            && quantity > 0
            && quantity <= QuoteCalculator.MaxQuantity;
    }
}
