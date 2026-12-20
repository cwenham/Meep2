using System.Numerics;
using Meep2.SDK.Library;
using Meep2.SDK.Numbers;

namespace Meep2.Modules.Books;

/// <summary>
/// A book whose items are worked out rather than stored, which can say where to start from a bound, as <c>from=</c>
/// gives one, or from now, for a sequence that only makes sense from here on (library-expansion.md, Q718).
/// </summary>
public interface ISequence
{
    /// <summary>The place of the first item at or after <paramref name="bound"/>, a number or a time.</summary>
    /// <exception cref="ArgumentException">The bound isn't one the sequence can start from; the message says why.</exception>
    long PlaceFrom(object bound);

    /// <summary>Where Enumerate starts when it keeps its own count and isn't told where: 0, or the next moon phase.</summary>
    long StartPlace(DateTime now) => 0;
}

/// <summary>
/// The Fibonacci sequence, from F(0) = 0 to F(4,786), the last number with no more than Meeplang's 1,000 digits (Q719).
/// An index past it is an error; Enumerate keeping its own count wraps back to F(0).
/// </summary>
public sealed class FibonacciBook : Book<FibonacciNumber>, ISequence
{
    /// <summary>The last place: F(4,786) has 1,000 digits, F(4,787) 1,001.</summary>
    public const long Last = 4786;

    /// <summary>The book.</summary>
    public static FibonacciBook Instance { get; } = new();

    private FibonacciBook()
        : base("Fibonacci")
    {
    }

    /// <inheritdoc/>
    public override long? Count => Last + 1;

    /// <inheritdoc/>
    public override long Place(long index) => index is >= 0 and <= Last
        ? index
        : throw new ArgumentOutOfRangeException(nameof(index), index < 0
            ? $"Fibonacci starts at F(0), so it has no item {index}."
            : $"Fibonacci ends at F(4,786), the last number with no more than 1,000 digits, so it has no item {index:N0}.");

    /// <inheritdoc/>
    public override BookItem ItemAt(long place)
    {
        var value = Number(place);
        return new FibonacciNumber { Book = Name, Index = place, Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture), Value = (BigDecimal)value };
    }

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place)
    {
        BigInteger a = Number(place), b = Number(place + 1);
        for (var i = place; i <= Last; i++)
        {
            yield return new FibonacciNumber { Book = Name, Index = i, Text = a.ToString(System.Globalization.CultureInfo.InvariantCulture), Value = (BigDecimal)a };
            (a, b) = (b, a + b);
        }
    }

    /// <inheritdoc/>
    public long PlaceFrom(object bound)
    {
        var n = Bounds.Whole(bound, "Fibonacci");
        for (var i = 0L; i <= Last; i++)
        {
            if (Number(i) >= n)
                return i;
        }
        throw new ArgumentException($"Fibonacci has no number at or above {n}.");
    }

    /// <summary>F(<paramref name="n"/>) by fast doubling: F(2k) = F(k)(2F(k+1) − F(k)), F(2k+1) = F(k)² + F(k+1)².</summary>
    public static BigInteger Number(long n)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        BigInteger a = 0, b = 1;
        for (var bit = 62; bit >= 0; bit--)
        {
            var c = a * ((2 * b) - a);
            var d = (a * a) + (b * b);
            (a, b) = ((n >> bit) & 1) == 0 ? (c, d) : (d, c + d);
        }
        return a;
    }
}

/// <summary>Turns <c>from=</c> bounds into what a sequence starts from.</summary>
internal static class Bounds
{
    public static BigInteger Whole(object bound, string book) => bound switch
    {
        long n => n,
        int n => n,
        decimal n when n == decimal.Truncate(n) => new BigInteger(n),
        BigDecimal n when BigDecimal.IsInteger(n) => (BigInteger)n,
        double n when n == Math.Floor(n) => new BigInteger(n),
        _ => throw new ArgumentException($"{book} starts from a whole number, and {bound} isn't one."),
    };

    public static DateTime Time(object bound, string book) => bound switch
    {
        DateTime time => time.ToUniversalTime(),
        DateTimeOffset time => time.UtcDateTime,
        DateOnly date => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        string text when DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var time) => time,
        _ => throw new ArgumentException($"{book} starts from a time, such as \"2026-12-19\", and {bound} isn't one."),
    };
}
