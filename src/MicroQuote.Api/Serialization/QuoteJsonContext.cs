using System.Text.Json.Serialization;
using MicroQuote.Catalog;

namespace MicroQuote.Api.Serialization;

/// <summary>
/// An error, shaped like RFC 9457 problem details.
/// </summary>
/// <remarks>
/// Hand-rolled rather than the framework's <c>ProblemDetails</c>. That type carries an open extension
/// dictionary, which the JSON source generator cannot render without falling back to reflection, and the
/// point of this project is that nothing on any path does that. The wire shape is the same.
/// </remarks>
/// <param name="Type">Stable URI identifying the problem kind.</param>
/// <param name="Title">Short human-readable summary.</param>
/// <param name="Status">HTTP status code.</param>
/// <param name="Detail">What went wrong with this particular request.</param>
/// <param name="TraceId">Correlates the failure with a trace and a log line.</param>
public readonly record struct ApiError(
    string Type,
    string Title,
    int Status,
    string Detail,
    string? TraceId);

/// <summary>What a catalog reload did.</summary>
/// <param name="PreviousVersion">Snapshot version before the swap.</param>
/// <param name="NewVersion">Snapshot version after it.</param>
/// <param name="SkuCount">Products now in the snapshot.</param>
/// <param name="RowsSkipped">Rows dropped as unparseable.</param>
/// <param name="DurationMs">How long the build and swap took.</param>
public readonly record struct ReloadResponse(
    long PreviousVersion,
    long NewVersion,
    int SkuCount,
    int RowsSkipped,
    double DurationMs);

/// <summary>Readiness detail.</summary>
/// <param name="Status">Ready or not.</param>
/// <param name="SnapshotVersion">Which snapshot is loaded, zero if none.</param>
/// <param name="SnapshotAgeSeconds">How stale it is.</param>
/// <param name="SkuCount">Products in it.</param>
public readonly record struct ReadinessResponse(
    string Status,
    long SnapshotVersion,
    double SnapshotAgeSeconds,
    int SkuCount);

/// <summary>
/// Compile-time serialization metadata for every type this API writes.
/// </summary>
/// <remarks>
/// Source generation is the single largest allocation saving on the response path. The reflection-based
/// serializer builds and caches type metadata on first use, then still walks it per call through
/// converters resolved at runtime; the generated code writes properties directly. Everything the API can
/// emit is listed here, so no path anywhere falls back to reflection.
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(Quote))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(ReloadResponse))]
[JsonSerializable(typeof(ReadinessResponse))]
public sealed partial class QuoteJsonContext : JsonSerializerContext;
