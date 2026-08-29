using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using MicroQuote.Api.Serialization;
using MicroQuote.Catalog;

namespace MicroQuote.Benchmarks;

/// <summary>
/// The work a request does, measured with and without the optimizations.
/// </summary>
/// <remarks>
/// <para>
/// This measures the response-production path rather than a full HTTP round trip, and that is a
/// deliberate methodological choice. Driving both APIs over HTTP from a client in the same process would
/// attribute the client's own allocations to the server, so a per-request allocation figure taken that way
/// would be wrong in a direction that flatters the result. Throughput and latency, where an in-process
/// client is fine, are measured separately by the load harness against services in containers.
/// </para>
/// <para>
/// Both sides do identical work: parse a region, find a product, price it, and write JSON. The only
/// differences are the ones the project is about, which is what makes the delta attributable.
/// </para>
/// </remarks>
[MemoryDiagnoser]
[MarkdownExporter]
public class QuotePathBenchmarks : IDisposable
{
    private const string RegionText = "us";

    private FrozenDictionary<string, SkuRecord> _frozen = null!;
    private Dictionary<string, SkuRecord> _plain = null!;
    private FrozenDictionary<string, SkuRecord>.AlternateLookup<ReadOnlySpan<char>> _bySpan;
    private string[] _skus = null!;
    private ArrayBufferWriter<byte> _buffer = null!;
    private Utf8JsonWriter _pooledWriter = null!;
    private JsonSerializerOptions _reflectionOptions = null!;
    private int _index;

    /// <summary>
    /// How many products the lookup ranges over.
    /// </summary>
    /// <remarks>
    /// One product stays in the CPU's cache and flatters every dictionary equally. A thousand is enough
    /// for the lookup to behave like it does under real traffic, which is where a frozen dictionary's
    /// layout actually earns anything.
    /// </remarks>
    [Params(1, 1000)]
    public int SkuSetSize { get; set; }

    /// <summary>Builds both catalogs and warms every lazy path.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _skus = [.. Enumerable.Range(1, SkuSetSize).Select(static i => $"SKU-{i:D7}")];

        Dictionary<string, SkuRecord> source = _skus.ToDictionary(
            static sku => sku,
            static sku => new SkuRecord(
                sku,
                unitPriceCents: 1999,
                "USD",
                taxRateBp: 725,
                [4820, 1500, 320],
                [new TierDiscount(10, 500), new TierDiscount(100, 1200)]),
            StringComparer.Ordinal);

        _plain = new Dictionary<string, SkuRecord>(source, StringComparer.Ordinal);
        _frozen = source.ToFrozenDictionary(StringComparer.Ordinal);
        _bySpan = _frozen.GetAlternateLookup<ReadOnlySpan<char>>();

        _buffer = new ArrayBufferWriter<byte>(1024);
        _pooledWriter = new Utf8JsonWriter(_buffer, new JsonWriterOptions { SkipValidation = true });

        // What the framework uses when nothing is configured: camelCase, resolved by reflection.
        _reflectionOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        // Force the reflection resolver to build and cache its metadata, so the first measured call is
        // not paying a one-time cost the steady state never pays again.
        _ = JsonSerializer.Serialize(SampleQuote(), _reflectionOptions);
    }

    /// <summary>Releases the writer.</summary>
    [GlobalCleanup]
    public void Cleanup() => Dispose();

    /// <inheritdoc />
    public void Dispose()
    {
        _pooledWriter?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The ordinary way: a string key, the reflection serializer, and a fresh string per response.
    /// </summary>
    [Benchmark(Baseline = true, Description = "Naive: string key, reflection JSON")]
    public int Naive()
    {
        string sku = _skus[NextIndex()].Trim();

        if (!Regions.TryParse(RegionText, out Region region) || !_plain.TryGetValue(sku, out SkuRecord? record))
        {
            return 0;
        }

        Quote quote = QuoteCalculator.Calculate(record, 20, region, 1, null);

        // Serializing to a string is what a controller returning an object effectively costs: the payload
        // is built once as UTF-16, then encoded to UTF-8 on the way out.
        string json = JsonSerializer.Serialize(quote, _reflectionOptions);
        return json.Length;
    }

    /// <summary>The optimized path: a span key, source-generated JSON, and a pooled writer.</summary>
    [Benchmark(Description = "Optimized: span key, source-generated JSON, pooled writer")]
    public int Optimized()
    {
        ReadOnlySpan<char> sku = _skus[NextIndex()].AsSpan().Trim();

        if (!Regions.TryParse(RegionText, out Region region) || !_bySpan.TryGetValue(sku, out SkuRecord? record))
        {
            return 0;
        }

        Quote quote = QuoteCalculator.Calculate(record, 20, region, 1, null);

        _buffer.ResetWrittenCount();
        _pooledWriter.Reset(_buffer);
        JsonSerializer.Serialize(_pooledWriter, quote, QuoteJsonContext.Default.Quote);
        _pooledWriter.Flush();

        return _buffer.WrittenCount;
    }

    /// <summary>Serialization alone, reflection resolver, fresh writer.</summary>
    [Benchmark(Description = "Serialize only: reflection")]
    public int SerializeReflection() => JsonSerializer.Serialize(SampleQuote(), _reflectionOptions).Length;

    /// <summary>Serialization alone, source generator, pooled writer.</summary>
    [Benchmark(Description = "Serialize only: source-generated")]
    public int SerializeSourceGenerated()
    {
        _buffer.ResetWrittenCount();
        _pooledWriter.Reset(_buffer);
        JsonSerializer.Serialize(_pooledWriter, SampleQuote(), QuoteJsonContext.Default.Quote);
        _pooledWriter.Flush();

        return _buffer.WrittenCount;
    }

    /// <summary>
    /// Lookup alone, ordinary dictionary and string key.
    /// </summary>
    /// <remarks>
    /// Measured because it was assumed to be a win and turned out not to be. Neither variant allocates,
    /// because <see cref="string.Trim()"/> returns the same instance when there is nothing to remove, and
    /// the frozen dictionary is only ahead when the whole working set sits in cache.
    /// </remarks>
    [Benchmark(Description = "Lookup only: Dictionary + string key")]
    public bool LookupDictionary() => _plain.ContainsKey(_skus[NextIndex()].Trim());

    /// <summary>Lookup alone, frozen dictionary, span key.</summary>
    [Benchmark(Description = "Lookup only: FrozenDictionary + span key")]
    public bool LookupFrozen() => _bySpan.ContainsKey(_skus[NextIndex()].AsSpan().Trim());

    private int NextIndex()
    {
        // Cycles through the working set so the lookup is not answered from one cache line every time.
        _index = _index + 1 < _skus.Length ? _index + 1 : 0;
        return _index;
    }

    private static Quote SampleQuote() => new(
        "SKU-0000001",
        "US",
        "USD",
        Quantity: 20,
        UnitPriceCents: 1999,
        QuantityTierDiscountBp: 500,
        DiscountCents: 1999,
        TaxCents: 2754,
        TotalPriceCents: 40735,
        AvailableUnits: 4820,
        SnapshotVersion: 7,
        TraceId: null);
}
