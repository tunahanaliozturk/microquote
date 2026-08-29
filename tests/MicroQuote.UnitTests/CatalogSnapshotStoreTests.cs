using System.Collections.Frozen;
using MicroQuote.Catalog;
using Shouldly;

namespace MicroQuote.UnitTests;

/// <summary>
/// The lock-free swap, hammered from several threads while it happens.
/// </summary>
/// <remarks>
/// This is the one piece of genuinely concurrent code in the project, and the failure it can have is the
/// worst kind: a reader seeing a half-built dictionary would not throw, it would return wrong prices. So
/// the test does what the load does, which is read continuously while the writer swaps underneath it.
/// </remarks>
public sealed class CatalogSnapshotStoreTests
{
    [Fact]
    public void A_store_starts_empty_and_is_not_ready()
    {
        var store = new CatalogSnapshotStore();

        store.Current.ShouldBeNull();
        store.HasLoaded.ShouldBeFalse();
        store.CurrentVersion.ShouldBe(0);
    }

    [Fact]
    public void Publishing_increments_the_version_and_keeps_one_previous_generation()
    {
        var store = new CatalogSnapshotStore();
        DateTimeOffset now = DateTimeOffset.UnixEpoch;

        CatalogSnapshot first = store.Publish(Snapshot("SKU-1"), now);
        first.Version.ShouldBe(1);
        store.Previous.ShouldBeNull();

        CatalogSnapshot second = store.Publish(Snapshot("SKU-2"), now);
        second.Version.ShouldBe(2);
        store.Current.ShouldBe(second);

        // Kept deliberately. A request that took its reference just before the swap is reading it, and
        // retaining it bounds the live set at two generations instead of however many the collector has
        // not reached yet.
        store.Previous.ShouldBe(first);
    }

    [Fact]
    public async Task A_reader_never_sees_a_torn_or_missing_snapshot_during_a_swap()
    {
        var store = new CatalogSnapshotStore();
        store.Publish(Snapshot("SKU-0"), DateTimeOffset.UnixEpoch);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        long reads = 0;

        // No cancellation token on the workers: a task cancelled before it starts would complete as
        // cancelled and Task.WhenAll would hide any assertion failure behind that. They watch the flag
        // instead, so a failure inside a reader is a failure of this test.
        Task[] readers =
        [
            .. Enumerable.Range(0, Environment.ProcessorCount).Select(_ => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    CatalogSnapshot? snapshot = store.Current;

                    // Every observation must be a complete snapshot: never null once one has been
                    // published, always with a version, and always with a dictionary that can be read.
                    snapshot.ShouldNotBeNull();
                    snapshot.Version.ShouldBeGreaterThan(0);
                    snapshot.Skus.Count.ShouldBe(1);
                    snapshot.Skus.Values.First().ShouldNotBeNull();

                    Interlocked.Increment(ref reads);
                }
            })),
        ];

        Task writer = Task.Run(() =>
        {
            int generation = 0;

            while (!stop.IsCancellationRequested)
            {
                store.Publish(Snapshot($"SKU-{++generation}"), DateTimeOffset.UnixEpoch);
                Thread.Yield();
            }
        });

        await Task.WhenAll([.. readers, writer]);

        Interlocked.Read(ref reads).ShouldBeGreaterThan(1000);
        store.CurrentVersion.ShouldBeGreaterThan(1);
    }

    [Fact]
    public void A_snapshot_finds_a_product_from_a_span_without_allocating_a_string()
    {
        // The route value has to be trimmed before use, and trimming a string allocates. Looking up by
        // span makes the trim a slice.
        CatalogSnapshot snapshot = new CatalogSnapshotStore()
            .Publish(Snapshot("WIDGET-100"), DateTimeOffset.UnixEpoch);

        snapshot.TryGetSku("  WIDGET-100  ".AsSpan().Trim(), out SkuRecord? record).ShouldBeTrue();
        record!.Sku.ShouldBe("WIDGET-100");

        snapshot.TryGetSku("widget-100".AsSpan(), out _).ShouldBeFalse();
    }

    private static FrozenDictionary<string, SkuRecord> Snapshot(string sku) =>
        new Dictionary<string, SkuRecord>(StringComparer.Ordinal)
        {
            [sku] = new SkuRecord(sku, 1999, "USD", 725, [10, 20, 30], []),
        }.ToFrozenDictionary(StringComparer.Ordinal);
}
