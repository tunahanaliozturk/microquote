using System.Collections.Frozen;

namespace MicroQuote.Catalog;

/// <summary>One step of a quantity-discount schedule.</summary>
/// <param name="MinQty">Smallest quantity this tier applies to.</param>
/// <param name="DiscountBp">Discount in basis points, so 500 is five percent.</param>
public readonly record struct TierDiscount(int MinQty, int DiscountBp);

/// <summary>
/// Everything the hot path needs about one product, already parsed.
/// </summary>
/// <remarks>
/// <para>
/// The database stores region availability and the discount schedule as <c>jsonb</c>. Parsing either one
/// per request would put a JSON reader and two allocations on the hot path for data that changes every
/// fifteen seconds at most. So both are parsed once, at load time, into shapes a request can read without
/// allocating: an array indexed by region, and an array of tiers sorted so the first match wins.
/// </para>
/// <para>
/// A class rather than a struct. Records live in a <see cref="FrozenDictionary{TKey, TValue}"/> and are
/// handed around by reference; copying roughly forty bytes on every lookup would cost more than the
/// indirection saves.
/// </para>
/// </remarks>
public sealed class SkuRecord
{
    private readonly int[] _regionAvailability;
    private readonly TierDiscount[] _tiers;

    /// <summary>Creates a record from already-parsed values.</summary>
    /// <param name="sku">Product identifier.</param>
    /// <param name="unitPriceCents">Price per unit, in cents.</param>
    /// <param name="currency">ISO 4217 code.</param>
    /// <param name="taxRateBp">Tax rate in basis points.</param>
    /// <param name="regionAvailability">Availability per region, indexed by <see cref="Region"/>.</param>
    /// <param name="tiers">Discount schedule. Order does not matter; it is sorted here.</param>
    public SkuRecord(
        string sku,
        int unitPriceCents,
        string currency,
        int taxRateBp,
        int[] regionAvailability,
        TierDiscount[] tiers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sku);
        ArgumentNullException.ThrowIfNull(regionAvailability);
        ArgumentNullException.ThrowIfNull(tiers);

        if (regionAvailability.Length != Regions.Count)
        {
            throw new ArgumentException(
                $"Availability must have one entry per region, got {regionAvailability.Length}.",
                nameof(regionAvailability));
        }

        Sku = sku;
        UnitPriceCents = unitPriceCents;
        Currency = currency;
        TaxRateBp = taxRateBp;
        _regionAvailability = regionAvailability;

        // Sorted highest-threshold first so the lookup takes the first tier a quantity reaches and stops.
        // Doing this once per load rather than per request is the whole reason this type exists.
        _tiers = [.. tiers.OrderByDescending(static tier => tier.MinQty)];
    }

    /// <summary>Product identifier.</summary>
    public string Sku { get; }

    /// <summary>Price per unit, in cents.</summary>
    public int UnitPriceCents { get; }

    /// <summary>ISO 4217 currency code.</summary>
    public string Currency { get; }

    /// <summary>Tax rate in basis points.</summary>
    public int TaxRateBp { get; }

    /// <summary>The discount schedule, highest threshold first.</summary>
    public ReadOnlySpan<TierDiscount> Tiers => _tiers;

    /// <summary>Units on hand in one region.</summary>
    /// <param name="region">The region.</param>
    public int AvailabilityIn(Region region) => _regionAvailability[(int)region];

    /// <summary>
    /// The discount that applies to a quantity, in basis points.
    /// </summary>
    /// <remarks>
    /// A linear scan over a sorted array of two or three entries, which beats any cleverer structure at
    /// this size and stays branch-predictable.
    /// </remarks>
    /// <param name="quantity">How many units.</param>
    public int DiscountBpFor(int quantity)
    {
        foreach (TierDiscount tier in _tiers)
        {
            if (quantity >= tier.MinQty)
            {
                return tier.DiscountBp;
            }
        }

        return 0;
    }
}
