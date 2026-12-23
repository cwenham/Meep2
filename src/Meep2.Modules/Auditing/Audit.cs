using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;

namespace Meep2.Modules.Auditing;

/// <summary>
/// Checks certificates for weaknesses and emits a finding for each one it finds, with the certificate as its parent:
/// <c>Enumerate "Root Certificates" all=true</c> → <c>Audit</c> → <c>WriteLine "{msg.Severity}: {msg}"</c>
/// (library-expansion.md, Q752). A certificate with nothing wrong makes nothing.
/// </summary>
/// <remarks>
/// <para>
/// It takes a <see cref="Certificate"/>, or any item that carries one (<see cref="ICarriesCertificate"/>), such as
/// a Root Certificates item. It reads the key from the certificate's own bytes, so a key the platform would refuse
/// to load is still checked.
/// </para>
/// <para>
/// What it looks for:
/// </para>
/// <list type="bullet">
/// <item><c>ec-small-key</c> (broken): an elliptic-curve key whose private key is no more than 4,096, as eMudhra's
/// intermediates' were in 2026 (one was 4). The first such check on each curve works the small keys out once, which
/// takes a moment.</item>
/// <item><c>ec-off-curve</c> (broken): a public key that isn't on its curve.</item>
/// <item><c>rsa-small-factor</c>, <c>rsa-close-primes</c>, <c>rsa-roca</c>, <c>rsa-shared-factor</c> (broken): an
/// RSA key with a prime below 100,000, primes close enough together for Fermat's method, the fingerprint of
/// Infineon's weak key generator (ROCA), or, with <c>across=true</c>, a prime shared with a key it has seen before.</item>
/// <item><c>rsa-exponent</c>: an exponent of 1 or an even one (broken), or one below 65,537 (notice).</item>
/// <item><c>small-key</c>: RSA below 2,048 bits (weak; broken below 1,024).</item>
/// <item><c>weak-signature</c> (weak): signed with MD2, MD5 or SHA-1 by an issuer. A root's signature on itself is left
/// out, as nobody checks it.</item>
/// <item><c>expired</c>, <c>revoked</c>, <c>unknown-curve</c> (notice).</item>
/// </list>
/// </remarks>
[Verb("Audit")]
[Emits(typeof(AuditFinding))]
public sealed class Audit(AuditParameters parameters) : AInflection<ICarriesCertificate>
{
    private const string RsaKey = "1.2.840.113549.1.1.1";
    private const string EcKey = "1.2.840.10045.2.1";

    private static readonly Dictionary<string, string> WeakSignatures = new()
    {
        ["1.2.840.113549.1.1.2"] = "MD2",
        ["1.2.840.113549.1.1.4"] = "MD5",
        ["1.2.840.113549.1.1.5"] = "SHA-1",
        ["1.3.14.3.2.29"] = "SHA-1",
        ["1.2.840.10045.4.1"] = "SHA-1",
        ["1.2.840.10040.4.3"] = "SHA-1",
    };

    private readonly SharedFactors? _shared = parameters?.Across is true ? new() : null;

    /// <inheritdoc/>
    protected override ValueTask HandleAsync(ICarriesCertificate message, ModuleContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(context);
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(message.Der.Span);
        }
        catch (CryptographicException exception)
        {
            context.EmitError($"Audit couldn't read the certificate: {exception.Message}", exception);
            return ValueTask.CompletedTask;
        }
        using (certificate)
        {
            foreach (var finding in Check(certificate, message.Revoked, context.Time.GetUtcNow().UtcDateTime))
                context.Emit(finding);
        }
        return ValueTask.CompletedTask;
    }

    private IEnumerable<AuditFinding> Check(X509Certificate2 certificate, bool revoked, DateTime now)
    {
        var subject = certificate.Subject;
        var thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        AuditFinding Finding(string check, string severity, string text) => new()
        {
            Check = check,
            Severity = severity,
            Subject = subject,
            Thumbprint = thumbprint,
            Text = text,
        };

        var findings = certificate.PublicKey.Oid.Value switch
        {
            RsaKey => Rsa(certificate, Finding),
            EcKey => Ec(certificate, Finding),
            _ => [],
        };
        foreach (var finding in findings)
            yield return finding;

        var selfSigned = certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);
        if (!selfSigned && certificate.SignatureAlgorithm.Value is { } algorithm && WeakSignatures.TryGetValue(algorithm, out var hash))
            yield return Finding("weak-signature", AuditSeverity.Weak, $"It's signed with {hash}, so a signature on another certificate could be made to match it.");
        if (certificate.NotAfter.ToUniversalTime() < now)
            yield return Finding("expired", AuditSeverity.Notice, $"It expired on {certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}.");
        if (revoked)
            yield return Finding("revoked", AuditSeverity.Notice, "It's on a list of revoked certificates.");
    }

    private List<AuditFinding> Rsa(X509Certificate2 certificate, Func<string, string, string, AuditFinding> finding)
    {
        BigInteger modulus, exponent;
        try
        {
            var reader = new AsnReader(certificate.PublicKey.EncodedKeyValue.RawData, AsnEncodingRules.BER).ReadSequence();
            modulus = reader.ReadInteger();
            exponent = reader.ReadInteger();
        }
        catch (AsnContentException)
        {
            return [finding("unreadable-key", AuditSeverity.Broken, "Its RSA key isn't written as RSA keys are.")];
        }

        var findings = new List<AuditFinding>();
        var bits = modulus.GetBitLength();
        if (bits < 1024)
            findings.Add(finding("small-key", AuditSeverity.Broken, $"Its RSA key is {bits} bits: small enough to factor."));
        else if (bits < 2048)
            findings.Add(finding("small-key", AuditSeverity.Weak, $"Its RSA key is {bits} bits, below the 2,048 that's been the least since 2013."));

        if (exponent.IsOne)
            findings.Add(finding("rsa-exponent", AuditSeverity.Broken, "Its RSA exponent is 1, so its signatures are just the hash."));
        else if (exponent.IsEven)
            findings.Add(finding("rsa-exponent", AuditSeverity.Broken, $"Its RSA exponent, {exponent}, is even, which no working RSA key has."));
        else if (exponent < 65537)
            findings.Add(finding("rsa-exponent", AuditSeverity.Notice, $"Its RSA exponent is {exponent}, below the usual 65,537: safe with proper padding, but a sign of old software."));

        if (RsaKeys.SmallFactor(modulus) is { } factor)
            findings.Add(finding("rsa-small-factor", AuditSeverity.Broken, $"Its RSA modulus divides by {factor}, so its private key is easy to find."));
        else if (RsaKeys.CloseFactors(modulus) is { } close)
            findings.Add(finding("rsa-close-primes", AuditSeverity.Broken, $"Its RSA primes are only {close.Larger - close.Smaller} apart, so Fermat's method factors it at once."));
        if (RsaKeys.HasRocaFingerprint(modulus))
            findings.Add(finding("rsa-roca", AuditSeverity.Broken, "Its RSA key has the fingerprint of Infineon's weak key generator (ROCA, CVE-2017-15361), so it can be factored."));
        if (_shared?.Add(modulus, certificate.Subject) is { } shared)
            findings.Add(finding("rsa-shared-factor", AuditSeverity.Broken, $"Its RSA modulus shares a prime with {shared.Subject}'s, so both keys can be factored."));
        return findings;
    }

    private static List<AuditFinding> Ec(X509Certificate2 certificate, Func<string, string, string, AuditFinding> finding)
    {
        string? oid;
        try
        {
            oid = certificate.PublicKey.EncodedParameters?.RawData is not { } parameters ? null : new AsnReader(parameters, AsnEncodingRules.BER).ReadObjectIdentifier();
        }
        catch (AsnContentException)
        {
            oid = null;
        }
        if (EllipticCurve.ByOid(oid) is not { } curve)
            return [finding("unknown-curve", AuditSeverity.Notice, $"Its key is on a curve Audit doesn't know ({oid ?? "given in full"}), so it wasn't checked.")];

        var point = certificate.PublicKey.EncodedKeyValue.RawData;
        var size = (point.Length - 1) / 2;
        if (point.Length < 3 || point[0] != 4 || point.Length != (2 * size) + 1)
            return [finding("unknown-curve", AuditSeverity.Notice, $"Its {curve.Name} key is compressed, which Audit doesn't read, so it wasn't checked.")];
        var x = new BigInteger(point.AsSpan(1, size), isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(point.AsSpan(1 + size, size), isUnsigned: true, isBigEndian: true);
        if (!curve.Contains(x, y))
            return [finding("ec-off-curve", AuditSeverity.Broken, $"Its public key isn't a point on {curve.Name}.")];
        if (curve.SmallKey(x, y) is { } key)
        {
            var said = key.Sign > 0 ? $"is {key}" : $"is the curve's order less {-key}";
            return [finding("ec-small-key", AuditSeverity.Broken, $"Its {curve.Name} private key {said}, so anyone can sign as it.")];
        }
        return [];
    }
}

/// <summary>Parameters for <see cref="Audit"/>.</summary>
public sealed record AuditParameters
{
    /// <summary>
    /// Also compares each RSA key with every one it has seen before, for a shared prime, which lets both be factored.
    /// It keeps every key it sees for as long as the pipeline runs.
    /// </summary>
    public bool Across { get; init; }
}

/// <summary>How bad an <see cref="AuditFinding"/> is.</summary>
public static class AuditSeverity
{
    /// <summary>The private key can be found, or the key doesn't work at all.</summary>
    public const string Broken = "broken";

    /// <summary>Below what's thought safe, but not known to be broken.</summary>
    public const string Weak = "weak";

    /// <summary>Worth knowing, but not a weakness of the key: expired, revoked, or not checked.</summary>
    public const string Notice = "notice";
}

/// <summary>A weakness <see cref="Audit"/> found in a certificate. Its text says what it is, in a sentence.</summary>
[Table("AuditFindings")]
public sealed record AuditFinding : Message, IHasText
{
    /// <summary>What was found, such as <c>ec-small-key</c> or <c>expired</c>.</summary>
    public string Check { get; init; } = "";

    /// <summary><c>broken</c>, <c>weak</c> or <c>notice</c> (<see cref="AuditSeverity"/>).</summary>
    public string Severity { get; init; } = "";

    /// <summary>The certificate's subject.</summary>
    public string Subject { get; init; } = "";

    /// <summary>The certificate's SHA-256 hash, in hexadecimal.</summary>
    public string Thumbprint { get; init; } = "";

    /// <summary>What's wrong, in a sentence.</summary>
    public string Text { get; init; } = "";
}
