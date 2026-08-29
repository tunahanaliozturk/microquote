using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MicroQuote.Catalog;

/// <summary>What one load produced.</summary>
/// <param name="Skus">The catalog.</param>
/// <param name="RowsRead">Rows returned by the scan.</param>
/// <param name="RowsSkipped">Rows dropped because their JSON columns would not parse.</param>
public readonly record struct CatalogLoad(
    FrozenDictionary<string, SkuRecord> Skus,
    int RowsRead,
    int RowsSkipped);

/// <summary>
/// The only thing in this system that talks to Postgres.
/// </summary>
/// <remarks>
/// Raw ADO.NET through <see cref="NpgsqlDataSource"/>, no ORM. The optimized path calls this once every
/// fifteen seconds for the whole table, and change tracking, expression trees and materialisation
/// machinery would all be pure cost for a read-only bulk scan that then gets frozen anyway.
/// </remarks>
public sealed partial class CatalogRepository(
    NpgsqlDataSource dataSource,
    ILogger<CatalogRepository> logger)
{
    private const string SelectAll = """
        SELECT sku, unit_price_cents, currency, tax_rate_bp, region_availability, tier_discount_schedule
        FROM catalog_sku
        """;

    private const string SelectOne = $"{SelectAll} WHERE sku = $1";

    /// <summary>Reads the whole catalog and freezes it.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<CatalogLoad> LoadAllAsync(CancellationToken cancellationToken)
    {
        // Sized up front. Growing a dictionary through two hundred thousand inserts costs a dozen
        // reallocations and copies, all of them avoidable.
        var builder = new Dictionary<string, SkuRecord>(1 << 18, StringComparer.Ordinal);

        int read = 0;
        int skipped = 0;

        await using NpgsqlCommand command = dataSource.CreateCommand(SelectAll);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            read++;

            if (TryReadRecord(reader, out SkuRecord? record))
            {
                builder[record.Sku] = record;
            }
            else
            {
                skipped++;
            }
        }

        // FrozenDictionary pays a real build cost here in exchange for faster lookups for the next fifteen
        // seconds of traffic. That trade only makes sense because this runs once per refresh and the
        // result is read many thousands of times.
        return new CatalogLoad(builder.ToFrozenDictionary(StringComparer.Ordinal), read, skipped);
    }

    /// <summary>
    /// Reads one product.
    /// </summary>
    /// <remarks>
    /// Used only by the naive baseline, which queries per request on purpose. Nothing on the optimized
    /// path calls this: that is the difference the whole comparison is about.
    /// </remarks>
    /// <param name="sku">Product identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<SkuRecord?> FindAsync(string sku, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand(SelectOne);
        command.Parameters.AddWithValue(sku);

        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return TryReadRecord(reader, out SkuRecord? record) ? record : null;
    }

    /// <summary>
    /// Materialises one row, refusing to let a bad row take the whole load down.
    /// </summary>
    /// <remarks>
    /// One hand-edited <c>jsonb</c> value should cost one product, not an entire refresh cycle. A row that
    /// will not parse is logged, counted and skipped, and the snapshot is published without it.
    /// </remarks>
    private bool TryReadRecord(NpgsqlDataReader reader, out SkuRecord record)
    {
        string sku = reader.GetString(0);

        try
        {
            record = new SkuRecord(
                sku,
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetInt32(3),
                ParseAvailability(reader.GetString(4)),
                ParseTiers(reader.GetString(5)));

            return true;
        }
#pragma warning disable CA1031 // One malformed row must not abort the refresh.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogRowSkipped(logger, sku, exception);
            record = null!;
            return false;
        }
    }

    private static int[] ParseAvailability(string json)
    {
        int[] availability = new int[Regions.Count];

        using JsonDocument document = JsonDocument.Parse(json);

        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            // A region the code does not know about is data from a later schema, not a broken row, so it
            // is ignored rather than treated as a parse failure.
            if (Regions.TryParse(property.Name, out Region region))
            {
                availability[(int)region] = property.Value.GetInt32();
            }
        }

        return availability;
    }

    private static TierDiscount[] ParseTiers(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        var tiers = new TierDiscount[root.GetArrayLength()];
        int index = 0;

        foreach (JsonElement element in root.EnumerateArray())
        {
            tiers[index++] = new TierDiscount(
                element.GetProperty("minQty").GetInt32(),
                element.GetProperty("discountBp").GetInt32());
        }

        return tiers;
    }

    [LoggerMessage(
        EventId = 4000,
        Level = LogLevel.Warning,
        Message = "Skipped catalog row {Sku}: its JSON columns could not be parsed.")]
    private static partial void LogRowSkipped(ILogger logger, string sku, Exception exception);
}
