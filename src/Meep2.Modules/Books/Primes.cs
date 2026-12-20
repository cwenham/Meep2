using System.Globalization;
using Meep2.SDK.Library;

namespace Meep2.Modules.Books;

/// <summary>
/// The prime numbers, worked out as they're wanted rather than stored (library-expansion.md, Q720): item 0 is 2, item
/// 999,999,999 (the billionth) is 22,801,763,489.
/// </summary>
/// <remarks>
/// <para>
/// Stepping through them sieves a segment at a time, with the sieve of Eratosthenes, and keeps the last segment, so
/// each next prime costs next to nothing. Asking for the <i>n</i>th prime estimates where it lies (Cipolla's formula),
/// counts the primes below that with Lucy Hedgehog's method, in about <i>x</i>^¾ steps, and sieves the gap.
/// </para>
/// <para>
/// It goes as far as the ten-billionth prime (252,097,800,623), which takes a few seconds to reach directly; a
/// pipeline stepping from there carries on past it. <see cref="Contains(long)"/> tests any whole number up to
/// 2⁶³ − 1 for primality, by Miller–Rabin with bases that make it exact in that range.
/// </para>
/// </remarks>
public sealed class PrimeBook : Book<PrimeNumber>, ISequence
{
    /// <summary>The largest index looked up directly, rather than stepped to.</summary>
    public const long MaxIndex = 9_999_999_999;

    private const int SmallLimit = 1 << 20; // the sieving primes: enough for numbers up to 2^40
    private const int SegmentSize = 1 << 18;
    private static readonly Lazy<long[]> s_small = new(() => SieveRange(0, SmallLimit, null));
    private Segment? _last;

    /// <summary>The book.</summary>
    public static PrimeBook Instance { get; } = new();

    private PrimeBook()
        : base("Primes")
    {
    }

    /// <inheritdoc/>
    public override long? Count => null;

    /// <inheritdoc/>
    public override long Place(long index) => index >= 0
        ? index
        : throw new ArgumentOutOfRangeException(nameof(index), $"Primes starts at item 0, which is 2, so it has no item {index}.");

    /// <inheritdoc/>
    public override BookItem ItemAt(long place)
    {
        var segment = _last;
        if (segment is null || place < segment.First || place >= segment.First + segment.Primes.Length + 1)
            segment = place < s_small.Value.Length ? null : FromNth(place);
        else if (place == segment.First + segment.Primes.Length)
            segment = Next(segment);
        if (segment is null)
            return Item(place, s_small.Value[place]);
        _last = segment;
        return Item(place, segment.Primes[place - segment.First]);
    }

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place)
    {
        for (var i = place; ; i++)
            yield return ItemAt(i);
    }

    /// <summary>Whether <paramref name="number"/> is prime, as <c>library["Primes"].Contains(msg.Count)</c> asks.</summary>
    public bool Contains(long number) => IsPrime(number);

    /// <summary>Whether the number written in <paramref name="key"/> is prime.</summary>
    public override bool Contains(string key) =>
        long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && IsPrime(number);

    /// <inheritdoc/>
    public long PlaceFrom(object bound)
    {
        var n = Bounds.Whole(bound, "Primes");
        if (n <= 2)
            return 0;
        var largest = 252_097_800_623L;
        if (n > largest)
            throw new ArgumentException($"Primes can start from numbers up to {largest:N0}, the ten-billionth prime, not {n:N0}.");
        return CountUpTo((long)n - 1);
    }

    /// <summary>How many primes there are up to and including <paramref name="x"/>, by Lucy Hedgehog's method.</summary>
    public static long CountUpTo(long x)
    {
        if (x < 2)
            return 0;
        if (x < SmallLimit)
        {
            var small = s_small.Value;
            var at = Array.BinarySearch(small, x);
            return at >= 0 ? at + 1 : ~at;
        }
        var r = (long)Math.Sqrt(x);
        while (r * r > x)
            r--;
        while ((r + 1) * (r + 1) <= x)
            r++;
        var high = new long[r + 1]; // high[i]: the count up to x / i
        var low = new long[r + 1];  // low[i]: the count up to i
        for (var i = 1L; i <= r; i++)
        {
            high[i] = (x / i) - 1;
            low[i] = i - 1;
        }
        for (var p = 2L; p <= r; p++)
        {
            if (low[p] == low[p - 1])
                continue;
            var below = low[p - 1];
            var square = p * p;
            var end = Math.Min(r, x / square);
            for (var i = 1L; i <= end; i++)
            {
                var d = i * p;
                high[i] -= (d <= r ? high[d] : low[x / d]) - below;
            }
            for (var i = r; i >= square; i--)
                low[i] -= low[i / p] - below;
        }
        return high[1];
    }

    /// <summary>Whether a number is prime, by Miller–Rabin with bases that make it exact below 2⁶⁴.</summary>
    public static bool IsPrime(long number)
    {
        if (number < 2)
            return false;
        ReadOnlySpan<long> bases = [2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37];
        foreach (var b in bases)
        {
            if (number % b == 0)
                return number == b;
        }
        var n = (ulong)number;
        var d = n - 1;
        var s = 0;
        while ((d & 1) == 0)
        {
            d >>= 1;
            s++;
        }
        foreach (var b in bases)
        {
            var x = Power((ulong)b, d, n);
            if (x == 1 || x == n - 1)
                continue;
            var composite = true;
            for (var i = 1; i < s && composite; i++)
            {
                x = (ulong)((UInt128)x * x % n);
                composite = x != n - 1;
            }
            if (composite)
                return false;
        }
        return true;
    }

    private static ulong Power(ulong b, ulong e, ulong m)
    {
        UInt128 result = 1, square = b % m;
        while (e > 0)
        {
            if ((e & 1) != 0)
                result = result * square % m;
            square = square * square % m;
            e >>= 1;
        }
        return (ulong)result;
    }

    private PrimeNumber Item(long place, long value) =>
        new() { Book = Name, Index = place, Text = value.ToString(CultureInfo.InvariantCulture), Value = value };

    // The segment that starts at the nth prime (from 0).
    private static Segment FromNth(long n)
    {
        if (n > MaxIndex)
            throw new ArgumentOutOfRangeException(nameof(n), $"Primes looks up primes as far as item {MaxIndex:N0}, not item {n:N0}; step there with Enumerate, which carries on past it.");
        var wanted = n + 1; // counting from 1
        var x = Estimate(wanted);
        var count = CountUpTo(x);
        if (count >= wanted)
        {
            // Back down from x, a segment at a time, until the segment that holds it.
            var high = x + 1;
            while (true)
            {
                var low = Math.Max(2, high - SegmentSize);
                var primes = SieveRange(low, high, s_small.Value);
                if (count - primes.Length < wanted)
                {
                    var at = (int)(wanted - (count - primes.Length) - 1);
                    return Starting(n, primes[at..], high);
                }
                count -= primes.Length;
                high = low;
            }
        }
        var start = x + 1;
        while (true)
        {
            var primes = SieveRange(start, start + SegmentSize, s_small.Value);
            if (count + primes.Length >= wanted)
            {
                var at = (int)(wanted - count - 1);
                return Starting(n, primes[at..], start + SegmentSize);
            }
            count += primes.Length;
            start += SegmentSize;
        }
    }

    // A segment that starts with the nth prime, from what's been sieved, topped up if it's short.
    private static Segment Starting(long n, long[] primes, long sievedTo) =>
        primes.Length > 0 ? new Segment(n, primes, sievedTo) : Next(new Segment(n, [], sievedTo));

    // The segment after this one.
    private static Segment Next(Segment segment)
    {
        var start = segment.SievedTo;
        while (true)
        {
            var primes = SieveRange(start, start + SegmentSize, s_small.Value);
            if (primes.Length > 0)
                return new Segment(segment.First + segment.Primes.Length, primes, start + SegmentSize);
            start += SegmentSize;
        }
    }

    // Cipolla's estimate of the nth prime (from 1), a little low or high.
    private static long Estimate(long n)
    {
        var l = Math.Log(n);
        var ll = Math.Log(l);
        var estimate = n * (l + ll - 1 + ((ll - 2) / l) - (((ll * ll) - (6 * ll) + 11) / (2 * l * l)));
        return (long)estimate;
    }

    // The primes in [low, high), using the sieving primes given, or finding them itself when there are none yet.
    private static long[] SieveRange(long low, long high, long[]? sievers)
    {
        low = Math.Max(low, 2);
        if (high <= low)
            return [];
        var composite = new bool[high - low];
        if (sievers is null)
        {
            for (long p = 2; p * p < high; p++)
            {
                if (composite[p - low])
                    continue;
                for (var m = p * p; m < high; m += p)
                    composite[m - low] = true;
            }
        }
        else
        {
            foreach (var p in sievers)
            {
                if (p * p >= high)
                    break;
                var first = Math.Max(p * p, (low + p - 1) / p * p);
                for (var m = first; m < high; m += p)
                    composite[m - low] = true;
            }
        }
        var primes = new List<long>();
        for (var i = 0; i < composite.Length; i++)
        {
            if (!composite[i])
                primes.Add(low + i);
        }
        return [.. primes];
    }

    // Consecutive primes from the First-th, and where sieving stopped.
    private sealed record Segment(long First, long[] Primes, long SievedTo);
}
