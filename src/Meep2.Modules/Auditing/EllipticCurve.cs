using System.Globalization;
using System.Numerics;

namespace Meep2.Modules.Auditing;

/// <summary>
/// One of the NIST prime curves, with just enough arithmetic for <see cref="Audit"/> to check a public key: that it's
/// on the curve, and that its private key isn't tiny, as eMudhra's intermediates' were (library-expansion.md, Q752).
/// It's for checking public keys, never for signing: nothing here runs in constant time.
/// </summary>
internal sealed class EllipticCurve
{
    /// <summary>The largest private key the small-key check looks for.</summary>
    public const int SmallestKeys = 4_096;

    private readonly Lazy<Dictionary<ulong, int>> _small;

    private EllipticCurve(string name, string oid, string p, string a, string b, string gx, string gy, string n)
    {
        Name = name;
        Oid = oid;
        P = Hex(p);
        A = Hex(a);
        B = Hex(b);
        G = (Hex(gx), Hex(gy));
        N = Hex(n);
        _small = new(SmallKeys);
    }

    /// <summary>P-256 (secp256r1).</summary>
    public static EllipticCurve P256 { get; } = new("P-256", "1.2.840.10045.3.1.7",
        "FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF",
        "FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFC",
        "5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B",
        "6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296",
        "4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5",
        "FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");

    /// <summary>P-384 (secp384r1).</summary>
    public static EllipticCurve P384 { get; } = new("P-384", "1.3.132.0.34",
        "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFFFF0000000000000000FFFFFFFF",
        "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFFFF0000000000000000FFFFFFFC",
        "B3312FA7E23EE7E4988E056BE3F82D19181D9C6EFE8141120314088F5013875AC656398D8A2ED19D2A85C8EDD3EC2AEF",
        "AA87CA22BE8B05378EB1C71EF320AD746E1D3B628BA79B9859F741E082542A385502F25DBF55296C3A545E3872760AB7",
        "3617DE4A96262C6F5D9E98BF9292DC29F8F41DBD289A147CE9DA3113B5F0B8C00A60B1CE1D7E819D7A431D7C90EA0E5F",
        "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFC7634D81F4372DDF581A0DB248B0A77AECEC196ACCC52973");

    /// <summary>P-521 (secp521r1).</summary>
    public static EllipticCurve P521 { get; } = new("P-521", "1.3.132.0.35",
        "01FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF",
        "01FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFC",
        "0051953EB9618E1C9A1F929A21A0B68540EEA2DA725B99B315F3B8B489918EF109E156193951EC7E937B1652C0BD3BB1BF073573DF883D2C34F1EF451FD46B503F00",
        "00C6858E06B70404E9CD9E3ECB662395B4429C648139053FB521F828AF606B4D3DBAA14B5E77EFE75928FE1DC127A2FFA8DE3348B3C1856A429BF97E7E31C2E5BD66",
        "011839296A789A3BC0045C8A5FB42C7D1BD998F54449579B446817AFBD17273E662C97EE72995EF42640C550B9013FAD0761353C7086A272C24088BE94769FD16650",
        "01FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFA51868783BF2F966B7FCC0148F709A5D03BB5C9B8899C47AEBB6FB71E91386409");

    /// <summary>The curves it knows, by their OID.</summary>
    public static IReadOnlyList<EllipticCurve> All { get; } = [P256, P384, P521];

    /// <summary>Its name, such as P-384.</summary>
    public string Name { get; }

    /// <summary>Its OID, as a certificate names it.</summary>
    public string Oid { get; }

    /// <summary>The prime its field is of.</summary>
    public BigInteger P { get; }

    /// <summary>The curve's <c>a</c>, in y² = x³ + ax + b.</summary>
    public BigInteger A { get; }

    /// <summary>The curve's <c>b</c>.</summary>
    public BigInteger B { get; }

    /// <summary>The generator.</summary>
    public (BigInteger X, BigInteger Y) G { get; }

    /// <summary>The generator's order.</summary>
    public BigInteger N { get; }

    /// <summary>The curve with this OID, or null.</summary>
    public static EllipticCurve? ByOid(string? oid) => All.FirstOrDefault(c => c.Oid == oid);

    /// <summary>Whether the point is on the curve.</summary>
    public bool Contains(BigInteger x, BigInteger y) =>
        x >= 0 && x < P && y >= 0 && y < P && Mod((y * y) - (((x * x) + A) * x) - B) == 0;

    /// <summary>k·G, or null for the point at infinity.</summary>
    public (BigInteger X, BigInteger Y)? Times(BigInteger k)
    {
        k = BigInteger.Remainder(k, N);
        if (k.Sign < 0)
            k += N;
        var result = Infinity;
        for (var bit = (int)k.GetBitLength() - 1; bit >= 0; bit--)
        {
            result = Double(result);
            if (!(k >> bit).IsEven)
                result = Add(result, G);
        }
        return Affine(result);
    }

    /// <summary>
    /// The private key of this public key, if it's no more than <see cref="SmallestKeys"/>, or its negation is: the
    /// first time it's asked, it works out k·G for every such k, which takes a moment.
    /// </summary>
    /// <returns>The key, negative where it's N minus that; or null.</returns>
    public BigInteger? SmallKey(BigInteger x, BigInteger y)
    {
        if (!_small.Value.TryGetValue(Low64(x), out var k) || Times(k) is not { } point || point.X != x)
            return null;
        return point.Y == y ? k : -k;
    }

    // The x of k·G for k from 1 to SmallestKeys, by its lowest 64 bits: adding G each time in Jacobian coordinates, then
    // making them affine with a single inverse (Montgomery's trick).
    private Dictionary<ulong, int> SmallKeys()
    {
        var xs = new BigInteger[SmallestKeys];
        var zs = new BigInteger[SmallestKeys];
        var point = (X: G.X, Y: G.Y, Z: BigInteger.One);
        for (var i = 0; i < SmallestKeys; i++)
        {
            if (i > 0)
                point = Add(point, G);
            xs[i] = point.X;
            zs[i] = Mod(point.Z * point.Z);
        }
        var products = new BigInteger[SmallestKeys];
        var running = BigInteger.One;
        for (var i = 0; i < SmallestKeys; i++)
            products[i] = running = Mod(running * zs[i]);
        var inverse = Inverse(running);
        var keys = new Dictionary<ulong, int>(SmallestKeys);
        for (var i = SmallestKeys - 1; i >= 0; i--)
        {
            var inverseZ = i > 0 ? Mod(inverse * products[i - 1]) : inverse;
            inverse = Mod(inverse * zs[i]);
            keys.TryAdd(Low64(Mod(xs[i] * inverseZ)), i + 1);
        }
        return keys;
    }

    private static readonly (BigInteger X, BigInteger Y, BigInteger Z) Infinity = (BigInteger.One, BigInteger.One, BigInteger.Zero);

    private (BigInteger X, BigInteger Y, BigInteger Z) Double((BigInteger X, BigInteger Y, BigInteger Z) p)
    {
        if (p.Z.IsZero || p.Y.IsZero)
            return Infinity;
        var yy = Mod(p.Y * p.Y);
        var s = Mod(4 * p.X * yy);
        var zz = Mod(p.Z * p.Z);
        var m = Mod((3 * p.X * p.X) + (A * zz * zz));
        var x = Mod((m * m) - (2 * s));
        var y = Mod((m * (s - x)) - (8 * yy * yy));
        return (x, y, Mod(2 * p.Y * p.Z));
    }

    // A Jacobian point plus an affine one.
    private (BigInteger X, BigInteger Y, BigInteger Z) Add((BigInteger X, BigInteger Y, BigInteger Z) p, (BigInteger X, BigInteger Y) q)
    {
        if (p.Z.IsZero)
            return (q.X, q.Y, BigInteger.One);
        var zz = Mod(p.Z * p.Z);
        var u = Mod(q.X * zz);
        var s = Mod(q.Y * p.Z * zz);
        var h = Mod(u - p.X);
        var r = Mod(s - p.Y);
        if (h.IsZero)
            return r.IsZero ? Double(p) : Infinity;
        var hh = Mod(h * h);
        var hhh = Mod(h * hh);
        var v = Mod(p.X * hh);
        var x = Mod((r * r) - hhh - (2 * v));
        var y = Mod((r * (v - x)) - (p.Y * hhh));
        return (x, y, Mod(p.Z * h));
    }

    private (BigInteger X, BigInteger Y)? Affine((BigInteger X, BigInteger Y, BigInteger Z) p)
    {
        if (p.Z.IsZero)
            return null;
        var inverse = Inverse(p.Z);
        var inverse2 = Mod(inverse * inverse);
        return (Mod(p.X * inverse2), Mod(p.Y * inverse2 * inverse));
    }

    private BigInteger Inverse(BigInteger value) => BigInteger.ModPow(value, P - 2, P);

    private BigInteger Mod(BigInteger value)
    {
        var r = BigInteger.Remainder(value, P);
        return r.Sign < 0 ? r + P : r;
    }

    private static ulong Low64(BigInteger value) => (ulong)(value & ulong.MaxValue);

    private static BigInteger Hex(string hex) => BigInteger.Parse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}
