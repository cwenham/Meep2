using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Meep2.Tests.Support;

/// <summary>
/// Certificates and CRLs signed by a test CA's key kept in memory, never joined to its certificate. On macOS, a key
/// joined to a certificate goes into a temporary keychain: joining takes about a second and each signature then about
/// half of one, one at a time for the whole machine, which in a full run is enough to time tests out. Signing in memory
/// takes a millisecond. So tests make certificates with these, not <c>CreateSelfSigned</c>, unless they need one joined
/// to its key.
/// </summary>
internal static class SignedInMemory
{
    /// <summary>A self-signed certificate for the request, signed by its own <paramref name="key"/>, without the key.</summary>
    public static X509Certificate2 SelfSignedWith(this CertificateRequest request, ECDsa key, DateTimeOffset notBefore, DateTimeOffset notAfter) =>
        request.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key), notBefore, notAfter, RandomNumberGenerator.GetBytes(8));

    /// <summary>A self-signed certificate for the request, signed by its own RSA <paramref name="key"/>, without the key.</summary>
    public static X509Certificate2 SelfSignedWith(this CertificateRequest request, RSA key, DateTimeOffset notBefore, DateTimeOffset notAfter) =>
        request.Create(request.SubjectName, X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1), notBefore, notAfter, RandomNumberGenerator.GetBytes(8));

    /// <summary>A certificate for the request, issued by <paramref name="issuer"/> and signed by its <paramref name="issuerKey"/>.</summary>
    public static X509Certificate2 IssuedBy(this CertificateRequest request, X509Certificate2 issuer, ECDsa issuerKey, DateTimeOffset notBefore, DateTimeOffset notAfter, byte[] serial) =>
        request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(issuerKey), notBefore, notAfter, serial);

    /// <summary>The CRL, numbered 1, issued by <paramref name="issuer"/> and signed by its <paramref name="issuerKey"/>, as DER.</summary>
    public static byte[] BuildBy(this CertificateRevocationListBuilder builder, X509Certificate2 issuer, ECDsa issuerKey, DateTimeOffset nextUpdate, DateTimeOffset thisUpdate) =>
        builder.Build(issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(issuerKey), BigInteger.One, nextUpdate, HashAlgorithmName.SHA256,
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, includeKeyIdentifier: true, includeIssuerAndSerial: false), thisUpdate);
}
