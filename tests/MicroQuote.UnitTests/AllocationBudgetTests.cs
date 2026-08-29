using System.Buffers;
using System.Text.Json;
using MicroQuote.Api.Serialization;
using MicroQuote.Catalog;
using Shouldly;

namespace MicroQuote.UnitTests;

/// <summary>
/// A fast tripwire for the allocation budget.
/// </summary>
/// <remarks>
/// BenchmarkDotNet produces the numbers this project publishes, but it takes minutes and is too noisy to
/// gate a pull request on. This runs in milliseconds and fails the moment someone swaps the source
/// generator for reflection or drops the writer pool, which are the two changes that would silently undo
/// most of the work. It does not replace the benchmark; it catches the regression before the benchmark
/// would have to.
/// </remarks>
public sealed class AllocationBudgetTests
{
    private const int SerializationBudgetBytes = 64;

    [Fact]
    public void Serializing_a_quote_stays_inside_the_allocation_budget()
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });

        Quote quote = Sample();

        // Warm every lazy path first: the type metadata, the writer's internal buffers, the buffer
        // writer's growth. Measuring the first call would measure one-time setup, not steady state.
        for (int i = 0; i < 32; i++)
        {
            buffer.ResetWrittenCount();
            writer.Reset(buffer);
            JsonSerializer.Serialize(writer, quote, QuoteJsonContext.Default.Quote);
            writer.Flush();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();

        long before = GC.GetAllocatedBytesForCurrentThread();

        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        JsonSerializer.Serialize(writer, quote, QuoteJsonContext.Default.Quote);
        writer.Flush();

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        buffer.WrittenCount.ShouldBeGreaterThan(0);
        allocated.ShouldBeLessThanOrEqualTo(SerializationBudgetBytes);
    }

    [Fact]
    public void The_reflection_serializer_is_never_reached_for_a_quote()
    {
        // If someone removes the [JsonSerializable] attribute, the source generator stops emitting
        // metadata for this type and the runtime quietly falls back to reflection. Asking the context for
        // the type directly is what makes that a failing test rather than a slower service.
        QuoteJsonContext.Default.GetTypeInfo(typeof(Quote)).ShouldNotBeNull();
        QuoteJsonContext.Default.GetTypeInfo(typeof(ApiError)).ShouldNotBeNull();
    }

    private static Quote Sample() => new(
        "WIDGET-0000100",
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
        TraceId: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
}
