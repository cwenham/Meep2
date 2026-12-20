using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meep2.SDK.Library;
using Meep2.SDK.Security;
using Meep2.SDK.Tables;

namespace Meep2.Modules.Books;

/// <summary>
/// An intermediate CA certificate from the CA Certificates book: one disclosed to CCADB under the public root
/// programs (library-expansion.md, Q751), for audits such as <c>Audit</c>'s. Like a root's, it's never a reason to
/// trust anyone.
/// </summary>
[Table("CaCertificates")]
public sealed record CaCertificate : BookItem, ICarriesCertificate
{
    /// <summary>The CA that owns it, as CCADB names it.</summary>
    public string Owner { get; init; } = "";

    /// <summary>The certificate that issued it, as CCADB names it.</summary>
    public string IssuedBy { get; init; } = "";

    /// <summary>Its subject's distinguished name.</summary>
    public string Subject { get; init; } = "";

    /// <summary>Its issuer's distinguished name.</summary>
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

    /// <summary>Its public key's size in bits.</summary>
    public long KeySize { get; init; }

    /// <summary>The SHA-256 hash of its public key (SubjectPublicKeyInfo), in hexadecimal.</summary>
    public string KeyHash { get; init; } = "";

    /// <summary>Whether a revocation list says not to trust it.</summary>
    public bool Revoked { get; init; }

    /// <summary>Which lists say so: <c>OneCRL</c>, <c>Microsoft</c> or <c>system</c>.</summary>
    public IReadOnlyList<string> RevokedBy { get; init; } = [];

    /// <summary>The certificate itself, as DER.</summary>
    public ReadOnlyMemory<byte> Der { get; init; }

    /// <summary>The certificate as a <see cref="Certificate"/>, for verbs that take one.</summary>
    public Certificate ToCertificate() => Certificate.FromDer(Der.Span);

    /// <summary>The certificate as PEM, as <c>Save … format=pem</c> writes it.</summary>
    public string ToPem() => PemEncoding.WriteString("CERTIFICATE", Der.Span);

    /// <summary>An item for this certificate, in the book named, with its owner, parent, place and revocation left to the book.</summary>
    public static CaCertificate Of(X509Certificate2 certificate, string book)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return new CaCertificate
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

/// <summary>What the certificate books say of each certificate.</summary>
internal static class CertificateFacts
{
    public static string Name(X509Certificate2 certificate) =>
        certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false) is { Length: > 0 } name ? name : certificate.Subject;

    public static string KeyAlgorithm(X509Certificate2 certificate) => certificate.PublicKey.Oid.FriendlyName switch
    {
        "RSA" => "RSA",
        "ECC" => "ECDSA",
        { } other => other,
        null => certificate.PublicKey.Oid.Value ?? "",
    };

    public static string KeyHash(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    public static long KeySize(X509Certificate2 certificate)
    {
        try
        {
            using var rsa = certificate.GetRSAPublicKey();
            if (rsa is not null)
                return rsa.KeySize;
            using var ec = certificate.GetECDsaPublicKey();
            return ec?.KeySize ?? 0;
        }
        catch (CryptographicException)
        {
            return 0;
        }
    }
}

/// <summary>
/// The lists Meep fetches for its certificate books (Q749, Q751): Mozilla's OneCRL, Microsoft's disallowed list and
/// CCADB's intermediates, each kept in one folder.
/// </summary>
/// <param name="folder">Where their copies are kept; Meep's library folder unless given.</param>
/// <param name="download">How they're fetched; over HTTP unless given.</param>
/// <param name="time">The clock; the system's unless given.</param>
public sealed class FetchedLists(string? folder = null, Func<Uri, byte[]>? download = null, TimeProvider? time = null)
{
    /// <summary>The lists, kept in Meep's library folder.</summary>
    public static FetchedLists Shared { get; } = new();

    /// <summary>Mozilla's OneCRL.</summary>
    public FetchedFile OneCrl { get; } = new("Mozilla's OneCRL", Books.OneCrl.Address, "onecrl.json", Books.OneCrl.WhyNot, folder, download, time);

    /// <summary>Microsoft's disallowed certificate list.</summary>
    public FetchedFile Microsoft { get; } = new("Microsoft's disallowed list", MicrosoftDisallowed.Address, "disallowedcertstl.cab", MicrosoftDisallowed.WhyNot, folder, download, time);

    /// <summary>CCADB's intermediate certificates.</summary>
    public FetchedFile Intermediates { get; } = new("CCADB's intermediate certificates", Ccadb.Address, "ccadb-intermediates.csv", Ccadb.WhyNot, folder, download, time);
}

/// <summary>
/// Every certificate a revocation list says not to trust: the machine's own Disallowed store, Mozilla's OneCRL and
/// Microsoft's disallowed list, the last two fetched and kept for six hours (library-expansion.md, Q749). Its items
/// come from outside Meep, so they're marked as a Fetch's are (Q750).
/// </summary>
public sealed class RevokedCertificateBook : Book<RevokedCertificate>
{
    private readonly LibraryPool _pool;
    private readonly FetchedLists _lists;

    /// <summary>The book, read through <paramref name="pool"/> from <paramref name="lists"/>.</summary>
    public RevokedCertificateBook(LibraryPool pool, FetchedLists lists)
        : base("Revoked Certificates")
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(lists);
        _pool = pool;
        _lists = lists;
    }

    /// <summary>The book, read through the shared pool from the shared lists.</summary>
    public static RevokedCertificateBook Instance { get; } = new(LibraryPool.Shared, FetchedLists.Shared);

    /// <inheritdoc/>
    public override long? Count => Read().Items.Length;

    /// <inheritdoc/>
    public override bool FromOutside => true;

    /// <inheritdoc/>
    public override IReadOnlyList<string> Problems => Read().Problems;

    /// <inheritdoc/>
    public override IReadOnlyList<string> KeyFields => [nameof(RevokedCertificate.SerialNumber), nameof(RevokedCertificate.KeyHash), nameof(RevokedCertificate.Hash)];

    /// <summary>What the lists say, to look certificates up in.</summary>
    public Revocations Revocations => Read().Revocations;

    /// <inheritdoc/>
    public override BookItem ItemAt(long place) => Read().Items[place];

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place) => Read().Items.Skip((int)place);

    /// <inheritdoc/>
    protected override IReadOnlyDictionary<string, long[]> Keys() =>
        _pool.Get(new KeysOf(Read()), () => (MakeKeys(Read().Items), 64L * 1024));

    private Lists Read() => _pool.Get(this, () =>
    {
        var problems = new List<string>();
        var items = new List<RevokedCertificate>(MachineList());
        items.AddRange(From(_lists.OneCrl, bytes => OneCrl.Parse(bytes, Name), problems));
        items.AddRange(From(_lists.Microsoft, bytes => MicrosoftDisallowed.Parse(bytes, Name), problems));
        var placed = items.Select((item, i) => item with { Book = Name, Index = i }).ToArray();
        return (new Lists(placed, problems, new Revocations(placed)), placed.Length * 512L);
    });

    // A fetched list's items, or none, with why.
    internal static IEnumerable<T> From<T>(FetchedFile file, Func<byte[], IReadOnlyList<T>> parse, List<string> problems)
    {
        var copy = file.Get();
        if (copy.Problem is { } problem)
            problems.Add(char.ToUpperInvariant(problem[0]) + problem[1..]);
        if (copy.Bytes is not { } bytes)
            return [];
        try
        {
            return parse(bytes);
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException or CryptographicException or FormatException)
        {
            problems.Add($"Couldn't read {file.Name}: {exception.Message}");
            return [];
        }
    }

    // The machine's own list of certificates not to trust, where it has one.
    private static IEnumerable<RevokedCertificate> MachineList()
    {
        var items = new List<RevokedCertificate>();
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            try
            {
                using var store = new X509Store(StoreName.Disallowed, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var certificate in store.Certificates)
                {
                    using (certificate)
                    {
                        items.Add(new RevokedCertificate
                        {
                            Text = CertificateFacts.Name(certificate),
                            Source = "system",
                            Subject = certificate.Subject,
                            Issuer = certificate.Issuer,
                            SerialNumber = Revocations.Serial(certificate.SerialNumberBytes.Span),
                            KeyHash = CertificateFacts.KeyHash(certificate),
                            Hash = certificate.GetCertHashString(HashAlgorithmName.SHA256),
                            HashOf = "certificate-sha256",
                        });
                    }
                }
            }
            catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException)
            {
                // Not every system has one; none means nothing is listed.
            }
        }
        return items.DistinctBy(item => item.Hash);
    }

    private sealed record Lists(RevokedCertificate[] Items, IReadOnlyList<string> Problems, Revocations Revocations);

    // The keys belong to the items read at the time.
    private sealed record KeysOf(Lists Lists)
    {
        public bool Equals(KeysOf? other) => other is not null && ReferenceEquals(Lists, other.Lists);

        public override int GetHashCode() => global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Lists);
    }
}

/// <summary>
/// Every intermediate CA certificate disclosed to CCADB under the public root programs, fetched and kept for six hours,
/// with <c>Revoked</c> from Revoked Certificates (library-expansion.md, Q751). Revoked ones leave CCADB's list, so
/// eMudhra's are found in Revoked Certificates, not here. Its items come from outside Meep (Q750).
/// </summary>
public sealed class CaCertificateBook : Book<CaCertificate>
{
    private readonly LibraryPool _pool;
    private readonly FetchedLists _lists;
    private readonly RevokedCertificateBook _revoked;

    /// <summary>The book, read through <paramref name="pool"/> from <paramref name="lists"/>.</summary>
    public CaCertificateBook(LibraryPool pool, FetchedLists lists, RevokedCertificateBook revoked)
        : base("CA Certificates")
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(lists);
        ArgumentNullException.ThrowIfNull(revoked);
        _pool = pool;
        _lists = lists;
        _revoked = revoked;
    }

    /// <summary>The book, read through the shared pool from the shared lists.</summary>
    public static CaCertificateBook Instance { get; } = new(LibraryPool.Shared, FetchedLists.Shared, RevokedCertificateBook.Instance);

    /// <inheritdoc/>
    public override long? Count => Read().Items.Length;

    /// <inheritdoc/>
    public override bool FromOutside => true;

    /// <inheritdoc/>
    public override IReadOnlyList<string> Problems => [.. Read().Problems, .. _revoked.Problems];

    /// <inheritdoc/>
    public override IReadOnlyList<string> KeyFields => [nameof(CaCertificate.Thumbprint), nameof(CaCertificate.KeyHash)];

    /// <inheritdoc/>
    public override BookItem ItemAt(long place) => Read().Items[place];

    /// <inheritdoc/>
    public override IEnumerable<BookItem> ItemsFrom(long place) => Read().Items.Skip((int)place);

    /// <inheritdoc/>
    protected override IReadOnlyDictionary<string, long[]> Keys() =>
        _pool.Get(new KeysOf(Read()), () => (MakeKeys(Read().Items), 256L * 1024));

    private Certificates Read() => _pool.Get(this, () =>
    {
        var problems = new List<string>();
        var revocations = _revoked.Revocations;
        var items = RevokedCertificateBook.From(_lists.Intermediates, bytes => Ccadb.Parse(bytes, Name), problems)
            .DistinctBy(item => item.Thumbprint)
            .Select((item, i) =>
            {
                using var certificate = X509CertificateLoader.LoadCertificate(item.Der.Span);
                var by = revocations.Of(certificate);
                return item with { Index = i, Revoked = by.Count > 0, RevokedBy = by };
            })
            .ToArray();
        return (new Certificates(items, problems), items.Sum(item => item.Der.Length + 768L));
    });

    private sealed record Certificates(CaCertificate[] Items, IReadOnlyList<string> Problems);

    private sealed record KeysOf(Certificates Certificates)
    {
        public bool Equals(KeysOf? other) => other is not null && ReferenceEquals(Certificates, other.Certificates);

        public override int GetHashCode() => global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Certificates);
    }
}
