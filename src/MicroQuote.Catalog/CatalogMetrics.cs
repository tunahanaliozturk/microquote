using System.Diagnostics.Metrics;

namespace MicroQuote.Catalog;

/// <summary>
/// The instruments behind this project's freshness and throughput claims.
/// </summary>
/// <remarks>
/// Per-request allocation is deliberately not metered here. Measuring it in process costs more than the
/// allocation it would report, so that number comes from BenchmarkDotNet and is committed under
/// <c>docs/benchmark-results</c> instead of pretended to be a live gauge.
/// </remarks>
public sealed class CatalogMetrics : IDisposable
{
    /// <summary>Name of the meter and the activity source.</summary>
    public const string SourceName = "MicroQuote";

    private readonly Meter _meter;
    private readonly CatalogSnapshotStore _store;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the instruments.</summary>
    /// <param name="meterFactory">Factory, so tests get an isolated meter.</param>
    /// <param name="store">Snapshot store, observed by the age gauge.</param>
    /// <param name="timeProvider">Clock.</param>
    public CatalogMetrics(IMeterFactory meterFactory, CatalogSnapshotStore store, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _meter = meterFactory.Create(SourceName);
        _store = store;
        _timeProvider = timeProvider;

        Requests = _meter.CreateCounter<long>(
            "microquote.quote.requests",
            unit: "{request}",
            description: "Quote requests, tagged by outcome.");

        SwapDuration = _meter.CreateHistogram<double>(
            "microquote.catalog.swap.duration",
            unit: "ms",
            description: "Time to build a new catalog snapshot and publish it.");

        RowParseErrors = _meter.CreateCounter<long>(
            "microquote.catalog.row_parse_errors",
            unit: "{row}",
            description: "Catalog rows skipped because their JSON columns could not be parsed.");

        // An observable gauge rather than something the refresher has to remember to update. If the
        // refresher stops running entirely, which is the failure worth alerting on, a gauge it had to push
        // would simply stop reporting; this one keeps climbing and trips the alert.
        _meter.CreateObservableGauge(
            "microquote.catalog.snapshot.age",
            ObserveSnapshotAge,
            unit: "s",
            description: "How long ago the current snapshot was loaded.");
    }

    /// <summary>Quote requests, tagged by outcome.</summary>
    public Counter<long> Requests { get; }

    /// <summary>Snapshot build-and-publish duration.</summary>
    public Histogram<double> SwapDuration { get; }

    /// <summary>Rows skipped during a load.</summary>
    public Counter<long> RowParseErrors { get; }

    /// <summary>Records one request outcome.</summary>
    /// <param name="outcome">One of hit, miss, not-found or invalid.</param>
    public void RecordRequest(string outcome) =>
        Requests.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();

    private IEnumerable<Measurement<double>> ObserveSnapshotAge()
    {
        CatalogSnapshot? current = _store.Current;

        if (current is not null)
        {
            yield return new Measurement<double>((_timeProvider.GetUtcNow() - current.LoadedAt).TotalSeconds);
        }
    }
}
