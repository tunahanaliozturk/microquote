using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MicroQuote.Catalog;

/// <summary>Refresh settings.</summary>
public sealed class CatalogRefreshOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "MicroQuote:Catalog";

    /// <summary>
    /// How often the catalog is re-read.
    /// </summary>
    /// <remarks>
    /// This interval is the staleness bound the API promises. A price corrected in Postgres becomes
    /// visible within one cycle, and read-your-writes is explicitly not offered in exchange for reads that
    /// never take a lock.
    /// </remarks>
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Load the catalog once during startup, before the host reports ready.</summary>
    public bool LoadOnStartup { get; init; } = true;
}

/// <summary>What a reload did.</summary>
/// <param name="PreviousVersion">Version before the swap.</param>
/// <param name="NewVersion">Version after it.</param>
/// <param name="SkuCount">Products in the new snapshot.</param>
/// <param name="RowsSkipped">Rows dropped as unparseable.</param>
/// <param name="Duration">How long the build and swap took.</param>
public readonly record struct ReloadResult(
    long PreviousVersion,
    long NewVersion,
    int SkuCount,
    int RowsSkipped,
    TimeSpan Duration);

/// <summary>
/// Rebuilds the catalog snapshot on a timer, and on demand.
/// </summary>
/// <remarks>
/// <para>
/// Runs in the same process as the reader. That is what makes an interlocked exchange a sufficient
/// publication mechanism: there is no second process, no shared cache and no network hop between the thing
/// that builds a snapshot and the thing that reads it.
/// </para>
/// <para>
/// A failed refresh is not an outage. Postgres being unreachable means the last good snapshot keeps
/// serving traffic and readiness stays true, because "has ever loaded" is the honest readiness question:
/// flipping to unready during a transient database blip would pull a perfectly healthy instance out of
/// rotation for no reason.
/// </para>
/// </remarks>
public sealed partial class CatalogRefresher(
    IServiceScopeFactory scopeFactory,
    CatalogSnapshotStore store,
    CatalogMetrics metrics,
    IOptions<CatalogRefreshOptions> options,
    TimeProvider timeProvider,
    ILogger<CatalogRefresher> logger) : BackgroundService
{
    // Coalesces concurrent reloads. Two simultaneous calls to the reload endpoint should cost one scan,
    // and the second caller should see the result of the first rather than start a competing one.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CatalogRefreshOptions _options = options?.Value
        ?? throw new ArgumentNullException(nameof(options));

    /// <summary>Builds a new snapshot and publishes it. Safe to call concurrently.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<ReloadResult> ReloadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            long started = timeProvider.GetTimestamp();
            long previousVersion = store.CurrentVersion;

            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            CatalogRepository repository = scope.ServiceProvider.GetRequiredService<CatalogRepository>();

            CatalogLoad load = await repository.LoadAllAsync(cancellationToken);
            CatalogSnapshot published = store.Publish(load.Skus, timeProvider.GetUtcNow());

            TimeSpan elapsed = timeProvider.GetElapsedTime(started);

            metrics.SwapDuration.Record(elapsed.TotalMilliseconds);

            if (load.RowsSkipped > 0)
            {
                metrics.RowParseErrors.Add(load.RowsSkipped);
            }

            LogSwapped(logger, published.Version, load.Skus.Count, load.RowsSkipped, elapsed.TotalMilliseconds);

            return new ReloadResult(
                previousVersion,
                published.Version,
                load.Skus.Count,
                load.RowsSkipped,
                elapsed);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.LoadOnStartup)
        {
            await TryReloadAsync(stoppingToken);
        }

        using var timer = new PeriodicTimer(_options.Interval, timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await TryReloadAsync(stoppingToken);
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    private async Task TryReloadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReloadAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
#pragma warning disable CA1031 // A failed refresh must not stop the refresher or the process.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            CatalogSnapshot? current = store.Current;

            LogRefreshFailed(
                logger,
                current?.Version ?? 0,
                current is null ? 0 : (timeProvider.GetUtcNow() - current.LoadedAt).TotalSeconds,
                exception);
        }
    }

    [LoggerMessage(
        EventId = 4100,
        Level = LogLevel.Information,
        Message = "Catalog snapshot {Version} published: {SkuCount} SKUs, {RowsSkipped} skipped, {DurationMs:0.0} ms.")]
    private static partial void LogSwapped(
        ILogger logger,
        long version,
        int skuCount,
        int rowsSkipped,
        double durationMs);

    [LoggerMessage(
        EventId = 4101,
        Level = LogLevel.Warning,
        Message = "Catalog refresh failed. Still serving snapshot {Version}, now {AgeSeconds:0} seconds old.")]
    private static partial void LogRefreshFailed(
        ILogger logger,
        long version,
        double ageSeconds,
        Exception exception);
}
