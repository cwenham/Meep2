using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meep2.SDK.Library;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;

namespace Meep2.Modules.Books;

/// <summary>A root certificate this machine trusts, from the Root Certificates book, for audits (library-expansion.md, Q722).</summary>
/// <remarks>
/// It's data about the machine, never a reason to trust anyone: no root from here vouches for a Meep peer (Q723). Its
/// <see cref="BookItem.Text"/> is the subject's common name, or the whole subject if it has none.
/// </remarks>
[Table("RootCertificates")]
public sealed record RootCertificate : BookItem, ICarriesCertificate
{
    /// <summary>Its subject's distinguished name.</summary>
    public string Subject { get; init; } = "";

    /// <summary>Its issuer's distinguished name: the same as the subject for a self-signed root.</summary>
    public string Issuer { get; init; } = "";

    /// <summary>When it starts to be valid, in UTC.</summary>
    public DateTime NotBefore { get; init; }

    /// <summary>When it stops being valid, in UTC.</summary>
    public DateTime NotAfter { get; init; }

    /// <summary>Its serial number, in hexadecimal.</summary>
    public string SerialNumber { get; init; } = "";

    /// <summary>Its SHA-256 hash, in hexadecimal, which it's looked up by.</summary>
    public string Thumbprint { get; init; } = "";

    /// <summary>Its public key's algorithm: <c>RSA</c>, <c>ECDSA</c> or another.</summary>
    public string KeyAlgorithm { get; init; } = "";

    /// <summary>Its public key's size in bits, such as 4096 for RSA or 384 for a P-384 key.</summary>
    public long KeySize { get; init; }

    /// <summary>The SHA-256 hash of its public key (SubjectPublicKeyInfo), in hexadecimal, as revocation lists name keys.</summary>
    public string KeyHash { get; init; } = "";

    /// <summary>Whether a revocation list says not to trust it: the machine's own, OneCRL or Microsoft's (Q749).</summary>
    public bool Revoked { get; init; }

    /// <summary>Which lists say it's revoked: <c>OneCRL</c>, <c>Microsoft</c>, or <c>system</c> for the machine's own.</summary>
    public IReadOnlyList<string> RevokedBy { get; init; } = [];

    /// <summary>The certificate itself, as DER.</summary>
    public ReadOnlyMemory<byte> Der { get; init; }

    /// <summary>The certificate as a <see cref="Certificate"/>, for verbs that take one, such as <c>Verify.Certificate</c>.</summary>
    public Certificate ToCertificate() => Certificate.FromDer(Der.Span);

    /// <summary>The certificate as PEM, as <c>Save … format=pem</c> writes it.</summary>
    public string ToPem() => PemEncoding.WriteString("CERTIFICATE", Der.Span);

    /// <summary>An item for this certificate, in the book named, with its place and revocation left to the book.</summary>
    public static RootCertificate Of(X509Certificate2 certificate, string book)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return new RootCertificate
        {
            Book = book,
            Text = CertificateFacts.Name(certificate),
            Subject = certificate.Subject,
            Issuer = certificate.Issuer,
            NotBefore = certificate.NotBefore.ToUniversalTime(),
            NotAfter = certificate.NotAfter.ToUniversalTime(),
            SerialNumber = certificate.SerialNumber,
            Thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256),
            KeyAlgorithm = CertificateFacts.KeyAlgorithm(certificate),
            KeySize = CertificateFacts.KeySize(certificate),
            KeyHash = CertificateFacts.KeyHash(certificate),
            Der = certificate.RawData,
        };
    }
}

/// <summary>
/// The root certificates this machine trusts, as .NET finds them: the System Roots keychain on macOS, OpenSSL's
/// certificate folder on Linux, the machine's Root store on Windows. Read through the <see cref="LibraryPool"/>, so the
/// book is read again once the pool lets it go and an OS update shows within minutes (Q722).
/// </summary>
public sealed class RootCertificateBook : Book<RootCertificate>
{
    private readonly LibraryPool _pool;
    private readonly RevokedCertificateBook _revoked;

    /// <summary>The book, read through <paramref name="pool"/>, with <c>Revoked</c> from <paramref name="revoked"/>.</summary>
    public RootCertificateBook(LibraryPool pool, RevokedCertificateBook revoked)
        : base("Root Certificates")
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(revoked);
        _pool = pool;
        _revoked = revoked;
    }

    /// <summary>The book, read through the shared pool, with <c>Revoked</c> from the shared revocation lists.</summary>
    public static RootCertificateBook Instance { get; } = new(LibraryPool.Shared, RevokedCertificateBook.Instance);

    /// <inheritdoc/>
    public override IReadOnlyList<string> Problems => _revoked.Problems;

    /// <inheritdoc/>
    public override long? Count => Items().Length;

    /// <inheritdoc/>
    public override IReadOnlyList<string> KeyFields => [nameof(RootCertificate.Thumbprint), nameof(RootCertificate.KeyHash)];

    /// <inheritdoc/>
    public override BookItem ItemAt(long place) => Items()[place];

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place) => Items().Skip((int)place);

    /// <inheritdoc/>
    protected override IReadOnlyDictionary<string, long[]> Keys() =>
        _pool.Get(new Pooled(this, Items()), () => (MakeKeys(Items()), 64L * 1024));

    // The machine's roots, in order of subject, read again once the pool has let them go.
    private RootCertificate[] Items() => _pool.Get(this, () =>
    {
        var revocations = _revoked.Revocations;
        using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var certificates = store.Certificates.Cast<X509Certificate2>().ToList();
        try
        {
            var items = certificates
                .Select(certificate => RootCertificate.Of(certificate, Name))
                .DistinctBy(item => item.Thumbprint)
                .OrderBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Thumbprint, StringComparer.Ordinal)
                .Select((item, i) =>
                {
                    using var certificate = X509CertificateLoader.LoadCertificate(item.Der.Span);
                    var by = revocations.Of(certificate);
                    return item with { Index = i, Revoked = by.Count > 0, RevokedBy = by };
                })
                .ToArray();
            return (items, items.Sum(item => item.Der.Length + 512L));
        }
        finally
        {
            foreach (var certificate in certificates)
                certificate.Dispose();
        }
    });

    // The keys belong to the items read at the time, so a fresh read makes fresh keys.
    private sealed record Pooled(RootCertificateBook Book, RootCertificate[] Items)
    {
        public bool Equals(Pooled? other) => other is not null && ReferenceEquals(Book, other.Book) && ReferenceEquals(Items, other.Items);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Items);
    }
}
