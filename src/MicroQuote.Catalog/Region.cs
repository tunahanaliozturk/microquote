namespace MicroQuote.Catalog;

/// <summary>
/// The regions a quote can be asked for.
/// </summary>
/// <remarks>
/// A fixed, compile-time set rather than a configurable list. That is what lets availability live in an
/// array indexed by the enum instead of a dictionary keyed by a string, which removes both a hash and a
/// string comparison from the hot path, and it makes validation a range check rather than a lookup.
/// </remarks>
public enum Region
{
    /// <summary>United States.</summary>
    US = 0,

    /// <summary>Europe.</summary>
    EU = 1,

    /// <summary>Asia-Pacific.</summary>
    APAC = 2,
}

/// <summary>Parsing and canonical rendering for <see cref="Region"/>.</summary>
public static class Regions
{
    /// <summary>How many regions there are. The size of every availability array.</summary>
    public const int Count = 3;

    // Indexed by (int)Region. Returning one of these means a response never allocates a region string.
    private static readonly string[] CanonicalNames = ["US", "EU", "APAC"];

    /// <summary>Every region, in enum order.</summary>
    public static ReadOnlySpan<string> Names => CanonicalNames;

    /// <summary>The canonical upper-case code for a region.</summary>
    /// <param name="region">The region.</param>
    public static string NameOf(Region region) => CanonicalNames[(int)region];

    /// <summary>
    /// Parses a region code, accepting any casing and returning the canonical form.
    /// </summary>
    /// <remarks>
    /// Hand-rolled rather than <see cref="Enum.TryParse{TEnum}(ReadOnlySpan{char}, bool, out TEnum)"/>.
    /// The framework version is fine, but it walks the enum's name table and does a case-insensitive
    /// comparison per candidate; with three known values of two to four characters, comparing spans
    /// directly is both shorter and free of any culture question.
    /// </remarks>
    /// <param name="value">The supplied code.</param>
    /// <param name="region">The parsed region.</param>
    public static bool TryParse(ReadOnlySpan<char> value, out Region region)
    {
        value = value.Trim();

        for (int index = 0; index < CanonicalNames.Length; index++)
        {
            if (value.Equals(CanonicalNames[index], StringComparison.OrdinalIgnoreCase))
            {
                region = (Region)index;
                return true;
            }
        }

        region = default;
        return false;
    }
}
