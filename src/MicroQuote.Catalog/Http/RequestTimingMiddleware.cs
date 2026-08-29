using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MicroQuote.Catalog.Http;

/// <summary>
/// Stamps every response with how long the server spent on it, in microseconds.
/// </summary>
/// <remarks>
/// <para>
/// Used by both APIs, on purpose. This is instrumentation rather than optimization, and without it in both
/// there is no shared clock to compare them on: a load generator's own round-trip time includes the
/// network and its own scheduling, which on a busy machine dwarfs the thing being measured.
/// </para>
/// <para>
/// The callback is static with explicit state, so registering it does not capture a closure per request.
/// The boxed tuple is the one allocation this adds, and it is why the response path is described as a
/// handful of bytes rather than zero.
/// </para>
/// </remarks>
/// <param name="next">The rest of the pipeline.</param>
public sealed class RequestTimingMiddleware(RequestDelegate next)
{
    /// <summary>Header carrying server-side handler duration in microseconds.</summary>
    public const string DurationHeader = "X-Handler-Duration-Us";

    /// <summary>Runs the pipeline, timing it.</summary>
    /// <param name="context">The request.</param>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        long started = Stopwatch.GetTimestamp();

        context.Response.OnStarting(
            static state =>
            {
                (HttpContext http, long start) = ((HttpContext, long))state;

                http.Response.Headers[DurationHeader] = Stopwatch
                    .GetElapsedTime(start)
                    .TotalMicroseconds
                    .ToString("F1", CultureInfo.InvariantCulture);

                return Task.CompletedTask;
            },
            (context, started));

        return next(context);
    }
}

/// <summary>Registration helper.</summary>
public static class RequestTimingMiddlewareExtensions
{
    /// <summary>Adds the server-side timing header. Register it first, so it times everything.</summary>
    /// <param name="app">The application.</param>
    public static IApplicationBuilder UseRequestTiming(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<RequestTimingMiddleware>();
    }
}
