using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meep2.Modules.Auditing;
using Meep2.Modules.Books;
using Meep2.SDK.Library;
using Meep2.SDK.Messages;
using Meep2.Tests.Support;

namespace Meep2.Tests.Meeplang;

/// <summary>The Audit verb's checks of certificates' keys (library-expansion.md, Q752).</summary>
public sealed class AuditTests
{
    // Certificates made into a book, audited, and what came out.
    private static async Task<List<AuditFinding>> Audited(IEnumerable<X509Certificate2> certificates, string audit = "Audit")
    {
        var book = new ListBook<RootCertificate>("Test Roots", certificates.Select(c => RootCertificate.Of(c, "Test Roots")));
        var run = await TestRun.Start($"""
            Interval 1ms count=1
                Enumerate "Test Roots" all=true
                    {audit}
                        Sink @buffer=100
            """, books: [book]);
        await Assert.That(run.Diagnostics).IsEqualTo("");
        await Assert.That(run.At("Sink").OfType<ErrorMessage>().Select(e => e.Error)).IsEmpty();
        return [.. run.At("Sink").Cast<AuditFinding>()];
    }

    private static X509Certificate2 SelfSigned(ECDsa key, string name, DateTimeOffset? until = null) =>
        new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA384)
            .SelfSignedWith(key, (until ?? DateTimeOffset.UtcNow).AddDays(-30), until ?? DateTimeOffset.UtcNow.AddYears(1));

    private static X509Certificate2 SelfSigned(RSA key, string name) =>
        new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .SelfSignedWith(key, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

    // An EC key whose private key is k, as eMudhra's were.
    private static ECDsa EcKey(EllipticCurve curve, ECCurve named, BigInteger k)
    {
        var size = (int)((curve.P.GetBitLength() + 7) / 8);
        var point = curve.Times(k)!.Value;
        var key = ECDsa.Create();
        key.ImportParameters(new ECParameters
        {
            Curve = named,
            D = Bytes(BigInteger.Remainder(k + curve.N, curve.N), size),
            Q = new ECPoint { X = Bytes(point.X, size), Y = Bytes(point.Y, size) },
        });
        return key;
    }

    private static byte[] Bytes(BigInteger value, int size)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        return bytes.Length == size ? bytes : [.. new byte[size - bytes.Length], .. bytes];
    }

    private static BigInteger Number(byte[] bigEndian) => new(bigEndian, isUnsigned: true, isBigEndian: true);

    [Test]
    public async Task The_curves_agree_with_the_platforms_own_keys()
    {
        foreach (var (curve, named) in new[] { (EllipticCurve.P256, ECCurve.NamedCurves.nistP256), (EllipticCurve.P384, ECCurve.NamedCurves.nistP384), (EllipticCurve.P521, ECCurve.NamedCurves.nistP521) })
        {
            using var key = ECDsa.Create(named);
            var parameters = key.ExportParameters(includePrivateParameters: true);
            var point = curve.Times(Number(parameters.D!));

            await Assert.That(curve.Contains(curve.G.X, curve.G.Y)).IsTrue();
            await Assert.That(curve.Times(curve.N)).IsNull();
            await Assert.That(point!.Value.X).IsEqualTo(Number(parameters.Q.X!));
            await Assert.That(point.Value.Y).IsEqualTo(Number(parameters.Q.Y!));
            await Assert.That(curve.SmallKey(point.Value.X, point.Value.Y)).IsNull();
        }
    }

    [Test]
    public async Task A_tiny_private_key_is_found_as_eMudhras_were()
    {
        using var four = EcKey(EllipticCurve.P384, ECCurve.NamedCurves.nistP384, 4);
        using var negated = EcKey(EllipticCurve.P256, ECCurve.NamedCurves.nistP256, EllipticCurve.P256.N - 200);
        using var fine = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var findings = await Audited([SelfSigned(four, "EM OV TLS CA - G3C"), SelfSigned(negated, "Negated"), SelfSigned(fine, "Fine")]);

        await Assert.That(findings.Select(f => (f.Check, f.Severity, f.Subject))).IsEquivalentTo(new[]
        {
            ("ec-small-key", AuditSeverity.Broken, "CN=EM OV TLS CA - G3C"),
            ("ec-small-key", AuditSeverity.Broken, "CN=Negated"),
        });
        await Assert.That(findings[0].Text).IsEqualTo("Its P-384 private key is 4, so anyone can sign as it.");
        await Assert.That(findings[1].Text).Contains("is the curve's order less 200");
    }

    [Test]
    public async Task RSA_keys_are_checked_for_size_and_for_primes_shared_between_them()
    {
        var p = Primes.Random(1024);
        var q = Primes.Random(1024);
        var r = Primes.Random(1024);
        using var first = Primes.Rsa(p, q);
        using var second = Primes.Rsa(p, r);
        using var small = RSA.Create(1024);
        using var fine = RSA.Create(2048);
        X509Certificate2[] certificates = [SelfSigned(first, "First"), SelfSigned(second, "Second"), SelfSigned(small, "Small"), SelfSigned(fine, "Fine")];

        var across = await Audited(certificates, "Audit across=true");
        var alone = await Audited(certificates);

        await Assert.That(across.Select(f => (f.Check, f.Severity, f.Subject))).IsEquivalentTo(new[]
        {
            ("rsa-shared-factor", AuditSeverity.Broken, "CN=Second"),
            ("small-key", AuditSeverity.Weak, "CN=Small"),
        });
        await Assert.That(across[0].Text).IsEqualTo("Its RSA modulus shares a prime with CN=First's, so both keys can be factored.");
        await Assert.That(alone.Select(f => f.Check)).IsEquivalentTo(["small-key"]);
    }

    [Test]
    public async Task Close_primes_and_small_factors_give_the_key_away()
    {
        var p = Primes.Random(1024);
        var q = Primes.Next(p + (BigInteger.One << 400));
        using var close = Primes.Rsa(p, q);

        var findings = await Audited([SelfSigned(close, "Close")]);

        await Assert.That(findings.Select(f => f.Check)).IsEquivalentTo(["rsa-close-primes"]);
        await Assert.That(RsaKeys.CloseFactors(p * q)).IsEqualTo((p, q));
        await Assert.That(RsaKeys.SmallFactor(p * 99_991)).IsEqualTo(99_991);
        await Assert.That(RsaKeys.SmallFactor(p * q)).IsNull();
    }

    [Test]
    public async Task The_ROCA_fingerprint_is_found_only_in_keys_shaped_as_Infineons_were()
    {
        // Infineon's primes were k·M + (65537^a mod M), M the product of the primes up to 167.
        var m = Enumerable.Range(2, 166).Where(n => Enumerable.Range(2, n - 2).All(d => n % d != 0)).Aggregate(BigInteger.One, (product, prime) => product * prime);
        BigInteger Shaped(int k, int a) => (k * m) + BigInteger.ModPow(65537, a, m);
        var roca = Shaped(1234567, 1001) * Shaped(7654321, 2002);

        await Assert.That(RsaKeys.HasRocaFingerprint(roca)).IsTrue();
        for (var i = 0; i < 5; i++)
        {
            using var key = RSA.Create(2048);
            await Assert.That(RsaKeys.HasRocaFingerprint(Number(key.ExportParameters(false).Modulus!))).IsFalse();
        }
    }

    [Test]
    public async Task Expired_and_weakly_signed_certificates_are_noted()
    {
        using var issuerKey = RSA.Create(2048);
        var issuerRequest = new CertificateRequest("CN=Issuer", issuerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var issuer = issuerRequest.SelfSignedWith(issuerKey, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        using var leafKey = RSA.Create(2048);
        using var sha1 = new CertificateRequest("CN=Old", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .Create(issuer.SubjectName, new Sha1Signer(issuerKey), DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), [1, 2, 3]);
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var expired = SelfSigned(oldKey, "Expired", DateTimeOffset.UtcNow.AddDays(-2).AddHours(1));

        var findings = await Audited([sha1, expired]);

        await Assert.That(findings.Select(f => (f.Check, f.Severity, f.Subject))).IsEquivalentTo(new[]
        {
            ("weak-signature", AuditSeverity.Weak, "CN=Old"),
            ("expired", AuditSeverity.Notice, "CN=Expired"),
        });
    }

    // .NET won't sign a certificate with SHA-1 any more, so this does, as CAs did until 2016.
    private sealed class Sha1Signer(RSA key) : X509SignatureGenerator
    {
        public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm) =>
            [0x30, 0x0D, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x05, 0x05, 0x00];

        public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm) =>
            key.SignData(data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);

        protected override PublicKey BuildPublicKey() => PublicKey.CreateFromSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _);
    }

    // Primes for keys made to order.
    private static class Primes
    {
        public static BigInteger Random(int bits)
        {
            var bytes = new byte[bits / 8];
            RandomNumberGenerator.Fill(bytes);
            bytes[0] |= 0xC0;
            bytes[^1] |= 1;
            return Next(new BigInteger(bytes, isUnsigned: true, isBigEndian: true));
        }

        public static BigInteger Next(BigInteger from)
        {
            var candidate = from.IsEven ? from + 1 : from;
            while (!IsPrime(candidate))
                candidate += 2;
            return candidate;
        }

        public static RSA Rsa(BigInteger p, BigInteger q)
        {
            if (p < q)
                (p, q) = (q, p);
            var n = p * q;
            var e = new BigInteger(65537);
            var d = Inverse(e, (p - 1) * (q - 1));
            var size = (int)((n.GetBitLength() + 7) / 8);
            var half = (size + 1) / 2;
            var key = RSA.Create();
            key.ImportParameters(new RSAParameters
            {
                Modulus = Bytes(n, size),
                Exponent = e.ToByteArray(isUnsigned: true, isBigEndian: true),
                D = Bytes(d, size),
                P = Bytes(p, half),
                Q = Bytes(q, half),
                DP = Bytes(d % (p - 1), half),
                DQ = Bytes(d % (q - 1), half),
                InverseQ = Bytes(Inverse(q, p), half),
            });
            return key;
        }

        private static bool IsPrime(BigInteger n)
        {
            foreach (var small in new[] { 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37 })
            {
                if ((n % small).IsZero)
                    return n == small;
            }
            var d = n - 1;
            var s = 0;
            while (d.IsEven)
            {
                d >>= 1;
                s++;
            }
            foreach (var a in new[] { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37, 41, 43, 47, 53 })
            {
                var x = BigInteger.ModPow(a, d, n);
                if (x.IsOne || x == n - 1)
                    continue;
                var composite = true;
                for (var i = 1; i < s && composite; i++)
                {
                    x = BigInteger.ModPow(x, 2, n);
                    composite = x != n - 1;
                }
                if (composite)
                    return false;
            }
            return true;
        }

        private static BigInteger Inverse(BigInteger value, BigInteger modulus)
        {
            var (oldR, r) = (value, modulus);
            var (oldS, s) = (BigInteger.One, BigInteger.Zero);
            while (!r.IsZero)
            {
                var quotient = oldR / r;
                (oldR, r) = (r, oldR - (quotient * r));
                (oldS, s) = (s, oldS - (quotient * s));
            }
            return ((oldS % modulus) + modulus) % modulus;
        }
    }
}
