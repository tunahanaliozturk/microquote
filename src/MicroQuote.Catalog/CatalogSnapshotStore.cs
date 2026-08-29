using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace MicroQuote.Catalog;

/// <summary>
/// One immutable view of the whole catalog.
/// </summary>
/// <remarks>
/// Built off to the side, published in one reference assignment, never mutated afterwards. Because it is
/// immutable, a request that captured it can keep reading it to completion even after a newer snapshot has
/// replaced it, which is what makes a swap invisible to readers rather than something they have to be
/// protected from with a lock.
/// </remarks>
/// <param name="Skus">Every product, keyed by SKU.</param>
/// <param name="Version">Increments on every successful load.</param>
/// <param name="LoadedAt">When this view was built.</param>
public sealed record CatalogSnapshot(
    FrozenDictionary<string, SkuRecord> Skus,
    long Version,
    DateTimeOffset LoadedAt)
{
    /// <summary>
    /// Looks products up by a span of characters instead of a string.
    /// </summary>
    /// <remarks>
    /// The SKU arrives as a route value that has to be trimmed before use. Trimming a string only
    /// allocates when there is something to remove, so this is not a saving on well-formed input; what it
    /// buys is that the untidy case costs the same as the tidy one, and that any future slicing of the key
    /// stays free. Built once per snapshot, because constructing it re-checks that the comparer supports
    /// span keys.
    ///
    /// Worth being precise about: the frozen dictionary itself did not measurably beat a plain one in this
    /// project's benchmark. See docs/benchmark-results.
    /// </remarks>
    private readonly FrozenDictionary<string, SkuRecord>.AlternateLookup<ReadOnlySpan<char>> _bySpan =
        Skus.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Finds a product without allocating.</summary>
    /// <param name="sku">Product identifier, already trimmed by the caller.</param>
    /// <param name="record">The product.</param>
    public bool TryGetSku(ReadOnlySpan<char> sku, [NotNullWhen(true)] out SkuRecord? record) =>
        _bySpan.TryGetValue(sku, out record);
}

/// <summary>
/// Holds the current snapshot and swaps it atomically.
/// </summary>
/// <remarks>
/// <para>
/// The entire concurrency design of the read path is this class. A reader takes one reference and works
/// from it; a writer builds a whole new snapshot and publishes it with a single interlocked exchange.
/// There is no lock on the read side, so a refresh cannot make a request wait, and there is no window in
/// which a reader can see a half-built dictionary, because the dictionary is finished before the reference
/// that points at it is ever visible.
/// </para>
/// <para>
/// The previous snapshot is deliberately kept alive for one more generation. Requests that are mid-flight
/// when a swap happens already hold their reference, so they would be safe regardless; retaining it makes
/// that explicit and keeps the working set bounded at two generations rather than however many the garbage
/// collector happens not to have reached yet.
/// </para>
/// </remarks>
public sealed class CatalogSnapshotStore
{
    private CatalogSnapshot? _current;
    private CatalogSnapshot? _previous;
    private long _version;

    /// <summary>
    /// The snapshot to answer from, or null before the first successful load.
    /// </summary>
    /// <remarks>
    /// A volatile read. Without it the JIT is free to hoist this out of a loop and hand a caller a stale
    /// reference indefinitely, which is exactly the kind of bug that only shows up under load on a machine
    /// nobody is watching.
    /// </remarks>
    public CatalogSnapshot? Current => Volatile.Read(ref _current);

    /// <summary>The snapshot replaced by the most recent swap. Kept so a swap never collects live data.</summary>
    public CatalogSnapshot? Previous => Volatile.Read(ref _previous);

    /// <summary>True once at least one load has succeeded. What readiness is gated on.</summary>
    public bool HasLoaded => Current is not null;

    /// <summary>Publishes a new snapshot built from the given records.</summary>
    /// <param name="skus">The catalog, already materialised.</param>
    /// <param name="loadedAt">When the load happened.</param>
    /// <returns>The published snapshot.</returns>
    public CatalogSnapshot Publish(FrozenDictionary<string, SkuRecord> skus, DateTimeOffset loadedAt)
    {
        ArgumentNullException.ThrowIfNull(skus);

        var next = new CatalogSnapshot(skus, Interlocked.Increment(ref _version), loadedAt);

        CatalogSnapshot? replaced = Interlocked.Exchange(ref _current, next);
        Volatile.Write(ref _previous, replaced);

        return next;
    }

    /// <summary>The version a swap would produce next. Used by the reload endpoint to report the delta.</summary>
    public long CurrentVersion => Volatile.Read(ref _version);
}
