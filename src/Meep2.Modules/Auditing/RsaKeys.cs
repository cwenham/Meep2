using System.Numerics;

namespace Meep2.Modules.Auditing;

/// <summary>
/// Checks of an RSA public key that find its private key, or show it was made badly: a small factor, primes close
/// together (Fermat), the ROCA fingerprint of Infineon's weak key generator, and a factor shared with another key
/// (library-expansion.md, Q752).
/// </summary>
internal static class RsaKeys
{
    /// <summary>The primes it tries as factors: all below this.</summary>
    public const int SmallPrimesBelow = 100_000;

    private static readonly Lazy<int[]> Primes = new(() => Sieve(SmallPrimesBelow));
    private static readonly Lazy<BigInteger> Primorial = new(() => Product(Primes.Value, 0, Primes.Value.Length));

    // The primes ROCA's fingerprint is read against, and the powers of 65537 modulo each.
    private static readonly Lazy<(int Prime, HashSet<int> Powers)[]> RocaGroups = new(() =>
        [.. Sieve(168).Select(p => (p, Powers(65537 % p, p)))]);

    /// <summary>The smallest prime below <see cref="SmallPrimesBelow"/> that divides it, or null.</summary>
    public static int? SmallFactor(BigInteger modulus)
    {
        if (modulus <= 1)
            return null;
        var common = BigInteger.GreatestCommonDivisor(modulus, BigInteger.Remainder(Primorial.Value, modulus));
        if (common.IsOne)
            return null;
        foreach (var prime in Primes.Value)
        {
            if ((modulus % prime).IsZero)
                return prime;
        }
        return null;
    }

    /// <summary>Its two factors, if they're so close together that Fermat's method finds them in a few steps.</summary>
    public static (BigInteger Smaller, BigInteger Larger)? CloseFactors(BigInteger modulus, int steps = 100)
    {
        if (modulus < 9 || modulus.IsEven)
            return null;
        var a = SquareRoot(modulus);
        if (a * a < modulus)
            a++;
        for (var i = 0; i < steps; i++, a++)
        {
            var b2 = (a * a) - modulus;
            var b = SquareRoot(b2);
            if (b * b == b2 && a - b > 1)
                return (a - b, a + b);
        }
        return null;
    }

    /// <summary>
    /// Whether it has the fingerprint of a key made by Infineon's RSALib before 2017 (ROCA, CVE-2017-15361): its
    /// primes are 65537 to some power, modulo a product of small primes, so the modulus is too, modulo each of them.
    /// A key made any other way has it by chance far less than once in a billion.
    /// </summary>
    public static bool HasRocaFingerprint(BigInteger modulus) =>
        modulus > 1 && RocaGroups.Value.All(g => g.Powers.Contains((int)(modulus % g.Prime)));

    /// <summary>The largest whole number whose square is no more than this.</summary>
    public static BigInteger SquareRoot(BigInteger value)
    {
        if (value.Sign <= 0)
            return BigInteger.Zero;
        var x = BigInteger.One << (int)((value.GetBitLength() + 1) / 2);
        while (true)
        {
            var y = (x + (value / x)) >> 1;
            if (y >= x)
                return x;
            x = y;
        }
    }

    private static HashSet<int> Powers(int generator, int prime)
    {
        var powers = new HashSet<int>();
        var power = 1;
        do
        {
            powers.Add(power);
            power = (int)((long)power * generator % prime);
        }
        while (!powers.Contains(power));
        return powers;
    }

    private static int[] Sieve(int below)
    {
        var composite = new bool[below];
        var primes = new List<int>();
        for (var i = 2; i < below; i++)
        {
            if (composite[i])
                continue;
            primes.Add(i);
            for (var j = (long)i * i; j < below; j += i)
                composite[j] = true;
        }
        return [.. primes];
    }

    private static BigInteger Product(int[] values, int from, int to) =>
        to - from == 1 ? values[from] : Product(values, from, (from + to) / 2) * Product(values, (from + to) / 2, to);
}

/// <summary>
/// The RSA moduli an <c>Audit across=true</c> has seen, so a key that shares a prime with an earlier one is found as
/// it comes: its greatest common divisor with the product of all before it (Q752). Keys seen twice, as a re-issued
/// certificate's are, aren't counted twice.
/// </summary>
internal sealed class SharedFactors
{
    private readonly List<(BigInteger Modulus, string Subject)> _seen = [];
    private readonly HashSet<BigInteger> _distinct = [];
    private BigInteger _product = BigInteger.One;

    /// <summary>How many different moduli it has seen.</summary>
    public int Count => _seen.Count;

    /// <summary>An earlier key that shares a prime with this one, and the prime; then remembers this one.</summary>
    public (string Subject, BigInteger Factor)? Add(BigInteger modulus, string subject)
    {
        if (modulus <= 1 || !_distinct.Add(modulus))
            return null;
        (string, BigInteger)? found = null;
        if (!BigInteger.GreatestCommonDivisor(modulus, BigInteger.Remainder(_product, modulus)).IsOne)
        {
            foreach (var (earlier, earlierSubject) in _seen)
            {
                var common = BigInteger.GreatestCommonDivisor(modulus, earlier);
                if (!common.IsOne)
                {
                    found = (earlierSubject, common);
                    break;
                }
            }
        }
        _seen.Add((modulus, subject));
        _product *= modulus;
        return found;
    }
}
