using MicroQuote.Catalog;
using Shouldly;

namespace MicroQuote.UnitTests;

/// <summary>
/// The pricing arithmetic, including every tier boundary.
/// </summary>
/// <remarks>
/// Discount tiers are where a pricing bug hides: the code usually works in the middle of a band and gets
/// the edge wrong by one. So the cases are the boundaries themselves, on both sides, rather than a
/// comfortable number from the middle of each range.
/// </remarks>
public sealed class QuoteCalculatorTests
{
    private static readonly TierDiscount[] Schedule =
    [
        new(MinQty: 10, DiscountBp: 500),
        new(MinQty: 100, DiscountBp: 1200),
    ];

    [Theory]
    [InlineData(1, 0)]
    [InlineData(9, 0)]
    [InlineData(10, 500)]
    [InlineData(11, 500)]
    [InlineData(99, 500)]
    [InlineData(100, 1200)]
    [InlineData(101, 1200)]
    [InlineData(100_000, 1200)]
    public void The_discount_changes_exactly_at_each_tier_boundary(int quantity, int expectedBp)
    {
        Record().DiscountBpFor(quantity).ShouldBe(expectedBp);
    }

    [Fact]
    public void A_schedule_given_out_of_order_still_resolves_correctly()
    {
        // The database column is JSON written by whoever last edited it, so the order it arrives in is not
        // something the hot path can rely on. Sorting happens once, at load.
        var record = new SkuRecord(
            "SKU-1",
            unitPriceCents: 1000,
            "USD",
            taxRateBp: 0,
            [10, 10, 10],
            [new TierDiscount(100, 1200), new TierDiscount(10, 500)]);

        record.DiscountBpFor(9).ShouldBe(0);
        record.DiscountBpFor(10).ShouldBe(500);
        record.DiscountBpFor(100).ShouldBe(1200);
    }

    [Fact]
    public void A_product_with_no_schedule_never_discounts()
    {
        var record = new SkuRecord("SKU-1", 1000, "USD", 0, [5, 5, 5], []);

        record.DiscountBpFor(1).ShouldBe(0);
        record.DiscountBpFor(1_000_000).ShouldBe(0);
    }

    [Fact]
    public void A_quote_totals_subtotal_minus_discount_plus_tax()
    {
        // 20 x 19.99 = 399.80, less 5% = 379.81, plus 7.25% tax = 27.54, total 407.35.
        Quote quote = QuoteCalculator.Calculate(Record(unitPriceCents: 1999, taxRateBp: 725), 20, Region.US, 7, null);

        quote.UnitPriceCents.ShouldBe(1999);
        quote.QuantityTierDiscountBp.ShouldBe(500);
        quote.DiscountCents.ShouldBe(1999L * 20 * 500 / 10_000);
        quote.TotalPriceCents.ShouldBe((1999L * 20) - quote.DiscountCents + quote.TaxCents);
        quote.SnapshotVersion.ShouldBe(7);
    }

    [Theory]
    [InlineData(100, 250, 3)]     // 2.5 exactly, rounds away from zero to 3
    [InlineData(100, 249, 2)]     // 2.49 rounds down
    [InlineData(100, 251, 3)]     // 2.51 rounds up
    [InlineData(0, 10_000, 0)]
    public void A_basis_point_share_rounds_half_away_from_zero(long amount, int basisPoints, long expected)
    {
        // Truncating instead would quietly favour the customer on every single line, and the drift only
        // becomes visible once someone reconciles a month of invoices.
        QuoteCalculator.RoundedShare(amount, basisPoints).ShouldBe(expected);
    }

    [Fact]
    public void The_arithmetic_holds_at_the_maximum_quantity()
    {
        // The largest quantity times a large unit price overflows a 32-bit integer well before it
        // overflows any real invoice, which is why every money value in the quote is a long.
        Quote quote = QuoteCalculator.Calculate(
            Record(unitPriceCents: 499_999),
            QuoteCalculator.MaxQuantity,
            Region.US,
            1,
            null);

        quote.TotalPriceCents.ShouldBeGreaterThan(int.MaxValue);
    }

    [Fact]
    public void An_out_of_stock_region_still_gets_a_priced_quote()
    {
        // Zero availability is an answer, not an error. The endpoint tests assert it is a 200; this
        // asserts the price is real rather than a placeholder.
        var record = new SkuRecord("SKU-1", 1999, "USD", 725, [100, 50, 0], Schedule);

        Quote quote = QuoteCalculator.Calculate(record, 5, Region.APAC, 1, null);

        quote.AvailableUnits.ShouldBe(0);
        quote.TotalPriceCents.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void Availability_is_read_per_region()
    {
        var record = new SkuRecord("SKU-1", 1000, "USD", 0, [11, 22, 33], []);

        record.AvailabilityIn(Region.US).ShouldBe(11);
        record.AvailabilityIn(Region.EU).ShouldBe(22);
        record.AvailabilityIn(Region.APAC).ShouldBe(33);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(QuoteCalculator.MaxQuantity + 1)]
    public void A_quantity_outside_the_allowed_range_is_refused(int quantity)
    {
        Should.Throw<ArgumentOutOfRangeException>(
            () => QuoteCalculator.Calculate(Record(), quantity, Region.US, 1, null));
    }

    [Fact]
    public void Availability_must_have_one_entry_per_region()
    {
        Should.Throw<ArgumentException>(
            () => new SkuRecord("SKU-1", 1000, "USD", 0, [1, 2], []));
    }

    private static SkuRecord Record(int unitPriceCents = 1999, int taxRateBp = 725) =>
        new("SKU-1", unitPriceCents, "USD", taxRateBp, [1000, 500, 250], Schedule);
}

/// <summary>Region parsing, which is on the hot path and therefore written by hand.</summary>
public sealed class RegionTests
{
    [Theory]
    [InlineData("US", Region.US)]
    [InlineData("us", Region.US)]
    [InlineData("Eu", Region.EU)]
    [InlineData("apac", Region.APAC)]
    [InlineData("  APAC  ", Region.APAC)]
    public void A_region_code_parses_whatever_its_casing(string input, Region expected)
    {
        Regions.TryParse(input, out Region region).ShouldBeTrue();
        region.ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("UK")]
    [InlineData("US ,EU")]
    [InlineData("AMERICAS")]
    public void An_unknown_region_code_is_refused(string input)
    {
        Regions.TryParse(input, out _).ShouldBeFalse();
    }

    [Fact]
    public void Every_response_echoes_the_canonical_upper_case_code()
    {
        // Callers should be able to compare the region they get back without normalising it first.
        Regions.TryParse("apac", out Region region).ShouldBeTrue();
        Regions.NameOf(region).ShouldBe("APAC");
    }
}
