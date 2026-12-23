using System.Buffers;
using System.Globalization;
using System.IO.Hashing;
using System.Numerics;
using System.Text;
using Meep2.SDK.Numbers;

namespace Meep2.SDK.Hashing;

/// <summary>
/// A hash that is the same in every process, on every machine and in every version of .NET, for anything that must
/// agree across them: which copy of a branch Distribute sends a key to, and later where the state store and Raft put a
/// key. .NET's own <see cref="object.GetHashCode"/> changes from one process to the next, so it can't be used for
/// these.
/// </summary>
/// <remarks>
/// The hash is XXH3, 64 bits, with seed 0 (XxHash3 in System.IO.Hashing), over fixed bytes: a string's UTF-8, a
/// Guid's 16 bytes in RFC 9562 order (big-endian, as it's written as text), and a key by its <see cref="KeyText"/>.
/// Changing any of this moves keys, so the tests pin known values.
/// </remarks>
public static class StableHash
{
    // Strings up to this many UTF-8 bytes are hashed from the stack, longer ones from a rented array.
    private const int StackBytes = 256;

    /// <summary>The hash of some bytes.</summary>
    public static ulong Of(ReadOnlySpan<byte> bytes) => XxHash3.HashToUInt64(bytes);

    /// <summary>The hash of a string's UTF-8 bytes. Unpaired surrogates become U+FFFD first, as UTF-8 has no form for them.</summary>
    public static ulong Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Encoding.UTF8.GetMaxByteCount(text.Length) <= StackBytes)
        {
            Span<byte> bytes = stackalloc byte[StackBytes];
            return Of(bytes[..Encoding.UTF8.GetBytes(text, bytes)]);
        }
        var rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetByteCount(text));
        try
        {
            return Of(rented.AsSpan(0, Encoding.UTF8.GetBytes(text, rented)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>The hash of a Guid's 16 bytes in RFC 9562 order, the order of its text, as the message codec writes it.</summary>
    public static ulong Of(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return Of(bytes);
    }

    /// <summary>The hash of a key, such as Distribute's <c>by</c>: the hash of its <see cref="KeyText"/>.</summary>
    public static ulong OfKey(object? key) => Of(KeyText(key));

    /// <summary>
    /// The hash of any value by what it holds, such as what <c>Changed</c> compares (changed.md, Q702): text, numbers and
    /// times as a key's are; lists item by item; JSON objects and dictionaries by name, whatever order they come in;
    /// bytes; and messages and other records by their data. A message's <c>Id</c>, <c>Created</c> and family aren't
    /// part of it, so two messages with the same content have the same hash.
    /// </summary>
    public static ulong OfValue(object? value) => ValueHash.Of(value);

    /// <summary>
    /// A key as text, so keys that are equal have the same text and hash: the number 1 and the string "1" are one key.
    /// A string is itself and null is empty. Numbers are written without trailing zeros, so 1.50 and 1.5 are one key,
    /// as are 0 and -0. Times are ISO 8601 to the tick, a <see cref="DateTimeOffset"/> in UTC so equal moments match.
    /// Anything else is <see cref="Convert.ToString(object, IFormatProvider)"/> with the invariant culture.
    /// </summary>
    public static string KeyText(object? key) => key switch
    {
        null => "",
        string text => text,
        double number => number == 0 ? "0" : number.ToString("R", CultureInfo.InvariantCulture),
        float number => number == 0 ? "0" : number.ToString("R", CultureInfo.InvariantCulture),
        decimal number => Trimmed((BigDecimal)number),
        BigDecimal number => Trimmed(number),
        DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset time => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        _ => Convert.ToString(key, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>
    /// Which of <paramref name="buckets"/> a hash falls in, from 0 to <paramref name="buckets"/> - 1, by jump consistent
    /// hashing (Lamping and Veach, 2014). Every bucket is equally likely, and going from n buckets to n + 1 moves only
    /// 1/(n + 1) of the keys, all of them to the new bucket, where a modulo would move most of them.
    /// </summary>
    /// <remarks>
    /// It takes about ln(n) steps. Its arithmetic is IEEE 754 doubles, which give the same answer on every machine
    /// .NET runs on. Buckets can only be added or taken away at the end; for members that leave from the middle, such
    /// as daemons, use rendezvous hashing over the same key hash.
    /// </remarks>
    public static int Bucket(ulong hash, int buckets)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(buckets);
        long bucket = -1, next = 0;
        while (next < buckets)
        {
            bucket = next;
            hash = unchecked(hash * 2862933555777941757UL + 1);
            next = (long)((bucket + 1) * ((double)(1L << 31) / ((hash >> 33) + 1)));
        }
        return (int)bucket;
    }

    /// <summary>
    /// A member's score for a key, for rendezvous (highest random weight) hashing (Thaler and Ravishankar, 1998): the
    /// member with the highest score owns the key (merging.md, Q592). <paramref name="key"/> is the key's hash, as
    /// <see cref="OfKey"/> gives it, and <paramref name="member"/> the member's, as <see cref="Of(string)"/> gives it of
    /// its ID. Taking a member away moves only the keys it owned, each to the member that scored next.
    /// </summary>
    public static ulong Rendezvous(ulong key, ulong member) => Mix(key ^ Mix(member));

    // SplitMix64's finaliser (Steele, Lea and Flood, 2014): every bit of the input changes about half of the output's.
    private static ulong Mix(ulong z)
    {
        z = unchecked(z + 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }

    // Equal numbers can differ in trailing zeros, which their text would keep.
    private static string Trimmed(BigDecimal number)
    {
        if (number.IsZero)
            return "0";
        var significand = number.Significand;
        var exponent = number.Exponent;
        while (true)
        {
            var shorter = BigInteger.DivRem(significand, 10, out var digit);
            if (!digit.IsZero)
                break;
            significand = shorter;
            exponent++;
        }
        return new BigDecimal(significand, exponent).ToString();
    }
}
