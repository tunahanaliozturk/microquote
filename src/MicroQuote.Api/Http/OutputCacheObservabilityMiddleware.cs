using Microsoft.Extensions.Primitives;

namespace MicroQuote.Api.Http;

/// <summary>
/// Reports whether the output cache answered a request.
/// </summary>
/// <remarks>
/// <para>
/// Sits outside the output-cache middleware, which is what makes it work. From out here a cached response
/// can be told apart from a computed one by whether the endpoint left its mark, and the header is written
/// per response rather than captured into the cached copy and replayed with a stale value forever.
/// </para>
/// <para>
/// Only the optimized API registers this. The baseline has no cache, and emitting a header claiming
/// otherwise would be a lie told by the instrumentation.
/// </para>
/// </remarks>
/// <param name="next">The rest of the pipeline.</param>
public sealed class OutputCacheObservabilityMiddleware(RequestDelegate next)
{
    /// <summary>Header saying whether the output cache answered.</summary>
    public const string CacheHeader = "X-Cache";

    /// <summary>Key the endpoint sets to record that it ran.</summary>
    public const string HandlerRanKey = "microquote.handler-ran";

    private static readonly StringValues Hit = new("HIT");
    private static readonly StringValues Miss = new("MISS");

    /// <summary>Runs the pipeline and reports the cache outcome.</summary>
    /// <param name="context">The request.</param>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.OnStarting(
            static state =>
            {
                var http = (HttpContext)state;
                http.Response.Headers[CacheHeader] = http.Items.ContainsKey(HandlerRanKey) ? Miss : Hit;
                return Task.CompletedTask;
            },
            context);

        return next(context);
    }
}

/// <summary>Registration helper.</summary>
public static class OutputCacheObservabilityExtensions
{
    /// <summary>Adds the cache-outcome header. Must run before output caching.</summary>
    /// <param name="app">The application.</param>
    public static IApplicationBuilder UseOutputCacheObservability(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<OutputCacheObservabilityMiddleware>();
    }
}
