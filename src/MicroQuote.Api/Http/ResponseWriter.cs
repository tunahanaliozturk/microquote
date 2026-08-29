using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.ObjectPool;

namespace MicroQuote.Api.Http;

/// <summary>
/// Keeps a <see cref="Utf8JsonWriter"/> per concurrent request rather than one per request.
/// </summary>
/// <remarks>
/// A writer carries an internal state stack and a scratch buffer, so constructing one per request is a
/// real allocation on the hottest path in the service. It is also designed to be reused: <c>Reset</c>
/// rebinds it to a new output with no other cost. This is where pooling actually pays, which is why it is
/// used here and not on the stateless calculator.
/// </remarks>
public sealed class Utf8JsonWriterPolicy : PooledObjectPolicy<Utf8JsonWriter>
{
    // Validation tracks open objects and arrays to catch malformed writes. Every write here comes from
    // generated code that is structurally correct by construction, so the bookkeeping buys nothing.
    private static readonly JsonWriterOptions Options = new() { SkipValidation = true, Indented = false };

    /// <inheritdoc />
    public override Utf8JsonWriter Create() => new(Stream.Null, Options);

    /// <inheritdoc />
    public override bool Return(Utf8JsonWriter obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        // Unbind from the response before going back in the pool. A writer holding a reference to a
        // finished request's body is both a leak and a way for one response to end up in another.
        obj.Reset(Stream.Null);
        return true;
    }
}

/// <summary>Writes JSON responses straight into the connection's output buffer.</summary>
public static class ResponseWriter
{
    private const string JsonContentType = "application/json; charset=utf-8";

    /// <summary>
    /// Serializes a value directly to the response body.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>HttpResponse.BodyWriter</c> is an <see cref="System.Buffers.IBufferWriter{T}"/> over Kestrel's
    /// own pooled output buffers, so writing into it copies the payload exactly once, from the serializer
    /// into memory the server was going to send anyway. Serializing to a stream, or to a rented array and
    /// then copying, adds a buffer and a copy for no benefit at this payload size.
    /// </para>
    /// <para>
    /// No <c>Content-Length</c> is set, because the length is not known until the body is written, and
    /// buffering the whole payload to learn it would undo the point. Kestrel frames the response with
    /// chunked encoding instead.
    /// </para>
    /// </remarks>
    /// <param name="context">The request.</param>
    /// <param name="writers">Pool of JSON writers.</param>
    /// <param name="value">What to serialize.</param>
    /// <param name="typeInfo">Source-generated metadata for the value.</param>
    /// <param name="statusCode">Status to send.</param>
    /// <typeparam name="TValue">Value type.</typeparam>
    public static ValueTask WriteJsonAsync<TValue>(
        HttpContext context,
        ObjectPool<Utf8JsonWriter> writers,
        TValue value,
        JsonTypeInfo<TValue> typeInfo,
        int statusCode = StatusCodes.Status200OK)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(writers);

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = JsonContentType;

        Utf8JsonWriter writer = writers.Get();

        try
        {
            writer.Reset(context.Response.BodyWriter);
            JsonSerializer.Serialize(writer, value, typeInfo);
            writer.Flush();
        }
        finally
        {
            // In a finally so a serializer throwing mid-write cannot strand the writer outside the pool,
            // or worse, leave it bound to a dead response.
            writers.Return(writer);
        }

        // The flush usually completes synchronously, because the payload is a few hundred bytes and the
        // socket has room. Returning a completed ValueTask in that case skips the async state machine
        // entirely, which is the difference between allocating per response and not.
        ValueTask<System.IO.Pipelines.FlushResult> flush =
            context.Response.BodyWriter.FlushAsync(context.RequestAborted);

        return flush.IsCompletedSuccessfully ? ValueTask.CompletedTask : Await(flush);

        static async ValueTask Await(ValueTask<System.IO.Pipelines.FlushResult> pending) => await pending;
    }
}
