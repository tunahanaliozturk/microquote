namespace MicroQuote.Catalog;

/// <summary>A priced quote. Every money value is an integer count of cents.</summary>
/// <param name="Sku">Product identifier.</param>
/// <param name="Region">Canonical upper-case region code.</param>
/// <param name="Currency">ISO 4217 code.</param>
/// <param name="Quantity">Units quoted.</param>
/// <param name="UnitPriceCents">Price per unit before discount.</param>
/// <param name="QuantityTierDiscountBp">Discount applied, in basis points.</param>
/// <param name="DiscountCents">Money taken off the subtotal.</param>
/// <param name="TaxCents">Tax on the discounted subtotal.</param>
/// <param name="TotalPriceCents">What the customer pays.</param>
/// <param name="AvailableUnits">Units on hand in the requested region.</param>
/// <param name="SnapshotVersion">Which catalog snapshot answered.</param>
/// <param name="TraceId">Correlates this response with a trace and a log line.</param>
public readonly record struct Quote(
    string Sku,
    string Region,
    string Currency,
    int Quantity,
    long UnitPriceCents,
    int QuantityTierDiscountBp,
    long DiscountCents,
    long TaxCents,
    long TotalPriceCents,
    int AvailableUnits,
    long SnapshotVersion,
    string? TraceId);

/// <summary>
/// The pricing arithmetic, shared verbatim by the optimized API and the baseline.
/// </summary>
/// <remarks>
/// <para>
/// Static, stateless, and allocation-free. The plan for this project called for pooling a calculator
/// object; that was dropped, because an object with no fields costs nothing to not create, and pooling one
/// would have been a line in a benchmark table that measured nothing. Pooling is applied where it actually
/// pays, which is the JSON writer on the response path.
/// </para>
/// <para>
/// All money is integer cents and all rates are basis points, so the same inputs give bit-identical
/// outputs in both APIs. That is what makes the byte-for-byte parity test between them meaningful: any
/// difference in the response body is a difference in serialization, never a rounding artefact.
/// </para>
/// </remarks>
public static class QuoteCalculator
{
    /// <summary>Largest quantity a caller may ask for.</summary>
    public const int MaxQuantity = 100_000;

    private const int BasisPointScale = 10_000;

    /// <summary>Prices a quantity of one product in one region.</summary>
    /// <param name="record">The product.</param>
    /// <param name="quantity">Units wanted. Must be positive and within <see cref="MaxQuantity"/>.</param>
    /// <param name="region">Where it ships.</param>
    /// <param name="snapshotVersion">Which snapshot answered.</param>
    /// <param name="traceId">Correlation id for the response body.</param>
    public static Quote Calculate(
        SkuRecord record,
        int quantity,
        Region region,
        long snapshotVersion,
        string? traceId)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quantity, MaxQuantity);

        // long throughout: the largest quantity times the largest sensible unit price overflows int well
        // before it overflows any real invoice.
        long subtotal = (long)record.UnitPriceCents * quantity;

        int discountBp = record.DiscountBpFor(quantity);
        long discount = RoundedShare(subtotal, discountBp);
        long discounted = subtotal - discount;
        long tax = RoundedShare(discounted, record.TaxRateBp);

        return new Quote(
            record.Sku,
            Regions.NameOf(region),
            record.Currency,
            quantity,
            record.UnitPriceCents,
            discountBp,
            discount,
            tax,
            discounted + tax,
            record.AvailabilityIn(region),
            snapshotVersion,
            traceId);
    }

    /// <summary>
    /// Applies a basis-point rate, rounding half away from zero.
    /// </summary>
    /// <remarks>
    /// Integer division alone truncates, which quietly favours the customer on every line and drifts from
    /// what an accountant expects. Adding half the divisor before dividing rounds to nearest, and doing it
    /// in integer arithmetic keeps the result reproducible everywhere rather than dependent on a floating
    /// point mode.
    /// </remarks>
    /// <param name="amountCents">The amount to take a share of.</param>
    /// <param name="basisPoints">The rate, in basis points.</param>
    public static long RoundedShare(long amountCents, int basisPoints) =>
        ((amountCents * basisPoints) + (BasisPointScale / 2)) / BasisPointScale;
}
