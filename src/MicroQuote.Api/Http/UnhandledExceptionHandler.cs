using System.Diagnostics;
using System.Text.Json;
using MicroQuote.Api.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.ObjectPool;

namespace MicroQuote.Api.Http;

/// <summary>
/// Turns an unhandled exception into the same error shape every other failure uses.
/// </summary>
/// <remarks>
/// <para>
/// Without this, a bug in the handler produces a bare 500 with an empty body. A caller then has a failed
/// request, no trace id, and nothing to quote in a support ticket, which is the worst possible moment to
/// have no correlation. Every other error response in this API carries a trace id; this makes the
/// unexpected one carry it too.
/// </para>
/// <para>
/// The exception itself is logged, never returned. A stack trace in a response body tells an attacker the
/// framework versions, the file layout and often the query shape, and tells a legitimate caller nothing
/// they can act on.
/// </para>
/// </remarks>
/// <param name="writers">Pool of JSON writers.</param>
/// <param name="logger">Logger.</param>
public sealed partial class UnhandledExceptionHandler(
    ObjectPool<Utf8JsonWriter> writers,
    ILogger<UnhandledExceptionHandler> logger) : IExceptionHandler
{
    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        string? traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;

        LogUnhandled(logger, httpContext.Request.Path, traceId, exception);

        if (httpContext.Response.HasStarted)
        {
            // The body is already going out, so the status line is long gone and anything written now
            // would corrupt the response. Logging it is all that is left.
            return false;
        }

        await ResponseWriter.WriteJsonAsync(
            httpContext,
            writers,
            new ApiError(
                "https://microquote.dev/problems/internal",
                "Internal error",
                StatusCodes.Status500InternalServerError,
                "The request could not be completed. Quote this trace id when reporting it.",
                traceId),
            QuoteJsonContext.Default.ApiError,
            StatusCodes.Status500InternalServerError);

        return true;
    }

    [LoggerMessage(
        EventId = 5000,
        Level = LogLevel.Error,
        Message = "Unhandled exception serving {Path}. Trace {TraceId}.")]
    private static partial void LogUnhandled(
        ILogger logger,
        string path,
        string? traceId,
        Exception exception);
}
