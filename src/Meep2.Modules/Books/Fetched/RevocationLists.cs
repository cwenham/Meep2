using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Meep2.SDK.Library;
using Meep2.SDK.Tables;

namespace Meep2.Modules.Books;

/// <summary>
/// A certificate a revocation list says not to trust, from the Revoked Certificates book (library-expansion.md,
/// Q722, Q749). Lists name a certificate in different ways, so an item has only some of these: OneCRL by issuer and
/// serial number, or by subject and key; Microsoft's list by a hash; the machine's own store by the whole certificate.
/// </summary>
[Table("RevokedCertificates")]
public sealed record RevokedCertificate : BookItem
{
    /// <summary>The list it's on: <c>OneCRL</c> (Mozilla's), <c>Microsoft</c> or <c>system</c> (the machine's own).</summary>
    public string Source { get; init; } = "";

    /// <summary>Its subject's distinguished name, where the list gives it.</summary>
    public string? Subject { get; init; }

    /// <summary>Its issuer's distinguished name, where the list gives it.</summary>
    public string? Issuer { get; init; }

    /// <summary>Its serial number, in hexadecimal, where the list gives it.</summary>
    public string? SerialNumber { get; init; }

    /// <summary>The SHA-256 hash of its public key (SubjectPublicKeyInfo), in hexadecimal, where the list gives it.</summary>
    public string? KeyHash { get; init; }

    /// <summary>A hash of it, in hexadecimal, where the list names it by one; <see cref="HashOf"/> says of what.</summary>
    public string? Hash { get; init; }

    /// <summary>
    /// What <see cref="Hash"/> is of: <c>certificate-sha256</c> or <c>certificate-sha1</c> (the whole certificate),
    /// <c>signed-part-md5</c> (Windows' "signature hash", the MD5 of the part its issuer signed), as Microsoft's
    /// list uses, or <c>sha384</c> for the 48-byte hashes some of its newer entries have, which Microsoft doesn't say
    /// are of what: they're matched against the SHA-384 of both the whole certificate and its signed part.
    /// </summary>
    public string? HashOf { get; init; }

    /// <summary>Where the list says why, such as a Bugzilla bug for OneCRL.</summary>
    public string? Reference { get; init; }

    /// <summary>
    /// OneCRL's own <c>enabled</c> flag for the entry. Mozilla doesn't document it, and Firefox appears to apply every
    /// entry whatever it says, so Meep counts every entry as revoked. True for the other lists.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>When the list says it was added or published, in UTC, where it says.</summary>
    public DateTime? Listed { get; init; }
}

/// <summary>What revocation lists say, to look a certificate up in, whichever way each list names it.</summary>
public sealed class Revocations
{
    private readonly Dictionary<string, List<string>> _keys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nothing revoked.</summary>
    public static Revocations None { get; } = new([]);

    /// <summary>What these lists' items say.</summary>
    public Revocations(IEnumerable<RevokedCertificate> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (var item in items)
        {
            if (item.Issuer is { } issuer && item.SerialNumber is { } serial)
                Add($"issued {issuer} {serial}", item.Source);
            if (item.Subject is { } subject && item.KeyHash is { } key)
                Add($"key {subject} {key}", item.Source);
            if (item.Hash is { } hash && item.HashOf is { } of)
                Add($"{of} {hash}", item.Source);
        }
    }

    /// <summary>The lists that say not to trust this certificate, such as <c>OneCRL</c>; none if none do.</summary>
    public IReadOnlyList<string> Of(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (_keys.Count == 0)
            return [];
        string[] keys =
        [
            $"issued {certificate.Issuer} {Serial(certificate.SerialNumberBytes.Span)}",
            $"key {certificate.Subject} {Convert.ToHexString(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()))}",
            $"certificate-sha256 {certificate.GetCertHashString(HashAlgorithmName.SHA256)}",
            $"certificate-sha1 {certificate.GetCertHashString(HashAlgorithmName.SHA1)}",
            $"signed-part-md5 {SignedPartMd5(certificate.RawData)}",
            $"sha384 {Convert.ToHexString(SHA384.HashData(certificate.RawData))}",
            $"sha384 {SignedPart(certificate.RawData, SHA384.HashData)}",
        ];
        return [.. keys.SelectMany(k => _keys.TryGetValue(k, out var sources) ? sources : []).Distinct()];
    }

    /// <summary>A serial number in hexadecimal, without leading zeros, as items keep it.</summary>
    public static string Serial(ReadOnlySpan<byte> bigEndian)
    {
        var start = 0;
        while (start < bigEndian.Length - 1 && bigEndian[start] == 0)
            start++;
        return Convert.ToHexString(bigEndian[start..]);
    }

    /// <summary>
    /// The MD5 of a certificate's signed part (its <c>tbsCertificate</c>), as Windows' "signature hash" is
    /// (CERT_SIGNATURE_HASH_PROP_ID, made by CryptHashToBeSigned), which Microsoft's disallowed list names
    /// certificates by. Not checked against a certificate on that list, as none is to hand: if it's wrong, it finds
    /// nothing, rather than the wrong certificate.
    /// </summary>
    public static string SignedPartMd5(ReadOnlySpan<byte> der) => SignedPart(der, MD5.HashData);

    private static string SignedPart(ReadOnlySpan<byte> der, Func<ReadOnlySpan<byte>, byte[]> hash)
    {
        try
        {
            var certificate = new AsnReader(der.ToArray(), AsnEncodingRules.DER).ReadSequence();
            return Convert.ToHexString(hash(certificate.ReadEncodedValue().Span));
        }
        catch (AsnContentException)
        {
            return "";
        }
    }

    private void Add(string key, string source)
    {
        if (!_keys.TryGetValue(key, out var sources))
            _keys[key] = sources = [];
        if (!sources.Contains(source))
            sources.Add(source);
    }
}

/// <summary>Reads Mozilla's OneCRL, as JSON from its Remote Settings server.</summary>
public static class OneCrl
{
    /// <summary>Where Firefox fetches it.</summary>
    public static Uri Address { get; } = new("https://firefox.settings.services.mozilla.com/v1/buckets/security-state/collections/onecrl/changeset?_expected=0");

    /// <summary>Why these bytes aren't OneCRL, or null if they are.</summary>
    public static string? WhyNot(byte[] bytes)
    {
        try
        {
            return Parse(bytes).Count == 0 ? "it has no entries" : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            return $"it isn't OneCRL's JSON: {exception.Message}";
        }
    }

    /// <summary>Its entries, as items of the book named.</summary>
    public static IReadOnlyList<RevokedCertificate> Parse(byte[] json, string book = "Revoked Certificates")
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var records = root.TryGetProperty("changes", out var changes) ? changes : root.GetProperty("data");
        var items = new List<RevokedCertificate>();
        foreach (var record in records.EnumerateArray())
        {
            string? Text(string name) => record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
            var listed = record.TryGetProperty("last_modified", out var modified) && modified.TryGetInt64(out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                : (DateTime?)null;
            var reference = record.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("bug", out var bug) && bug.ValueKind == JsonValueKind.String ? bug.GetString() : null;
            var enabled = !record.TryGetProperty("enabled", out var flag) || flag.ValueKind != JsonValueKind.False;
            RevokedCertificate item;
            if (Text("issuerName") is { } issuer && Text("serialNumber") is { } serial)
            {
                var issuerName = new X500DistinguishedName(Convert.FromBase64String(issuer)).Name;
                var number = Revocations.Serial(Convert.FromBase64String(serial));
                item = new RevokedCertificate { Text = $"serial {number} from {CommonName(issuerName)}", Issuer = issuerName, SerialNumber = number };
            }
            else if (Text("subject") is { } subject && Text("pubKeyHash") is { } key)
            {
                var subjectName = new X500DistinguishedName(Convert.FromBase64String(subject)).Name;
                item = new RevokedCertificate { Text = CommonName(subjectName), Subject = subjectName, KeyHash = Convert.ToHexString(Convert.FromBase64String(key)) };
            }
            else
            {
                continue;
            }
            items.Add(item with { Book = book, Source = "OneCRL", Reference = reference, Enabled = enabled, Listed = listed });
        }
        return items;
    }

    /// <summary>A distinguished name's common name, or the whole name if it has none.</summary>
    public static string CommonName(string distinguished)
    {
        foreach (var part in distinguished.Split(", "))
        {
            if (part.StartsWith("CN=", StringComparison.Ordinal))
                return part[3..].Trim('"');
        }
        return distinguished;
    }
}

/// <summary>
/// Reads Microsoft's disallowed certificate list, as Windows Update fetches it: a cabinet file holding a certificate
/// trust list signed by Microsoft. It's fetched over plain HTTP, as Windows does, so the signature is what's trusted.
/// </summary>
public static class MicrosoftDisallowed
{
    /// <summary>Where Windows fetches it.</summary>
    public static Uri Address { get; } = new("http://ctldl.windowsupdate.com/msdownload/update/v3/static/trustedr/en/disallowedcertstl.cab");

    /// <summary>
    /// The SHA-256 hash of the public key of "Microsoft Certificate List CA 2024", which signs the list's signer, as
    /// seen on 20 December 2026; the CA is valid until 2035. A list signed under another key is refused, and the last
    /// good copy serves, until Meep learns the new key.
    /// </summary>
    public const string ListCaKey = "47ED214881EE69ED5D5701E7CFC66EF47B11FA1A2471F85ED952DEC0EBD37849";

    private static readonly Dictionary<string, string> HashKinds = new()
    {
        ["1.3.6.1.4.1.311.10.11.3"] = "certificate-sha1",
        ["1.3.6.1.4.1.311.10.11.15"] = "signed-part-md5",
        ["2.16.840.1.101.3.4.2.1"] = "certificate-sha256",
    };

    /// <summary>Why these bytes aren't Microsoft's signed list, or null if they are.</summary>
    public static string? WhyNot(byte[] bytes)
    {
        try
        {
            Parse(bytes);
            return null;
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException or AsnContentException)
        {
            return exception.Message;
        }
    }

    /// <summary>Its entries, as items of the book named, once its signature is checked.</summary>
    /// <exception cref="InvalidDataException">It isn't the list, or isn't signed by Microsoft's list CA.</exception>
    public static IReadOnlyList<RevokedCertificate> Parse(byte[] cabinet, string book = "Revoked Certificates")
    {
        var list = new SignedCms();
        list.Decode(Cabinet.SingleFile(cabinet));
        Check(list);

        var trustList = new AsnReader(list.ContentInfo.Content, AsnEncodingRules.DER).ReadSequence();
        if (trustList.PeekTag().HasSameClassAndValue(Asn1Tag.Integer))
            trustList.ReadInteger(); // version
        trustList.ReadSequence(); // what it's for
        if (trustList.PeekTag().HasSameClassAndValue(Asn1Tag.PrimitiveOctetString))
            trustList.ReadOctetString(); // its name
        if (trustList.PeekTag().HasSameClassAndValue(Asn1Tag.Integer))
            trustList.ReadInteger(); // its sequence number
        var published = ReadTime(trustList);
        if (trustList.PeekTag().HasSameClassAndValue(Asn1Tag.UtcTime) || trustList.PeekTag().HasSameClassAndValue(Asn1Tag.GeneralizedTime))
            ReadTime(trustList); // next update
        var algorithm = trustList.ReadSequence().ReadObjectIdentifier();
        var hashOf = HashKinds.GetValueOrDefault(algorithm)
            ?? throw new InvalidDataException($"it names certificates by {algorithm}, which Meep doesn't know");

        var items = new List<RevokedCertificate>();
        if (trustList.HasData && trustList.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
        {
            var subjects = trustList.ReadSequence();
            while (subjects.HasData)
            {
                var identifier = subjects.ReadSequence().ReadOctetString();
                var hash = Convert.ToHexString(identifier);
                items.Add(new RevokedCertificate
                {
                    Book = book,
                    Text = $"Microsoft's {hash}",
                    Source = "Microsoft",
                    Hash = hash,
                    // The list says which hash it uses, but some newer entries are 48 bytes, as SHA-384 is (Q749).
                    HashOf = identifier.Length == 48 ? "sha384" : hashOf,
                    Listed = published,
                });
            }
        }
        return items;
    }

    private static DateTime ReadTime(AsnReader reader) =>
        (reader.PeekTag().HasSameClassAndValue(Asn1Tag.UtcTime) ? reader.ReadUtcTime() : reader.ReadGeneralizedTime()).UtcDateTime;

    // The signature, by a signer whose certificate Microsoft's list CA issued, as the list carries them. The signer's
    // certificate may have expired: Microsoft signs with short-lived ones, and the list was valid when it was signed.
    private static void Check(SignedCms list)
    {
        if (list.SignerInfos.Count != 1 || list.SignerInfos[0].Certificate is not { } signer)
            throw new InvalidDataException("it isn't signed by one signer whose certificate it carries");
        list.CheckSignature(verifySignatureOnly: true);
        var listCa = list.Certificates.Cast<X509Certificate2>()
            .FirstOrDefault(c => Convert.ToHexString(SHA256.HashData(c.PublicKey.ExportSubjectPublicKeyInfo())) == ListCaKey)
            ?? throw new InvalidDataException("it isn't signed under Microsoft's certificate list CA that Meep knows");
        // The chain is built only to check the signer's certificate was signed with the list CA's key: Microsoft's root
        // isn't on every machine, so an unknown root is allowed, and the list CA's key is what's pinned.
        using var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.Add(listCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority | X509VerificationFlags.IgnoreNotTimeValid
            | X509VerificationFlags.IgnoreWrongUsage | X509VerificationFlags.IgnoreInvalidPolicy;
        chain.Build(signer);
        var signedByListCa = chain.ChainElements.Count >= 2
            && chain.ChainElements[1].Certificate.RawData.AsSpan().SequenceEqual(listCa.RawData)
            && !chain.ChainElements[0].ChainElementStatus.Any(s => s.Status is X509ChainStatusFlags.NotSignatureValid or X509ChainStatusFlags.Revoked);
        if (!signedByListCa)
            throw new InvalidDataException($"its signer, {signer.Subject}, wasn't issued by Microsoft's certificate list CA ({string.Join(", ", chain.ChainStatus.Select(s => s.Status))})");
    }
}

/// <summary>Reads the one file in a Microsoft cabinet file, stored or compressed with MSZIP in one block.</summary>
internal static class Cabinet
{
    public static byte[] SingleFile(byte[] cabinet)
    {
        var span = cabinet.AsSpan();
        if (span.Length < 44 || !span[..4].SequenceEqual("MSCF"u8))
            throw new InvalidDataException("it isn't a cabinet file");
        var flags = BitConverter.ToUInt16(span[30..]);
        var at = 36;
        int folderReserve = 0, dataReserve = 0;
        if ((flags & 4) != 0)
        {
            var headerReserve = BitConverter.ToUInt16(span[at..]);
            folderReserve = span[at + 2];
            dataReserve = span[at + 3];
            at += 4 + headerReserve;
        }
        var dataAt = (int)BitConverter.ToUInt32(span[at..]);
        var blocks = BitConverter.ToUInt16(span[(at + 4)..]);
        var compression = BitConverter.ToUInt16(span[(at + 6)..]) & 0xF;
        _ = folderReserve;
        if (blocks != 1 || compression is not (0 or 1))
            throw new InvalidDataException($"it has {blocks} blocks compressed with method {compression}, and Meep reads only one block, stored or MSZIP");
        var size = BitConverter.ToUInt16(span[(dataAt + 4)..]);
        var data = span.Slice(dataAt + 8 + dataReserve, size);
        if (compression == 0)
            return data.ToArray();
        if (!data[..2].SequenceEqual("CK"u8))
            throw new InvalidDataException("its MSZIP block doesn't start with CK");
        using var deflate = new System.IO.Compression.DeflateStream(new MemoryStream(data[2..].ToArray()), System.IO.Compression.CompressionMode.Decompress);
        using var file = new MemoryStream();
        deflate.CopyTo(file);
        return file.ToArray();
    }
}

/// <summary>
/// Reads CCADB's list of every intermediate certificate disclosed under the public root programs, as CSV with each
/// certificate's PEM (Q751). Revoked ones drop out of it, so they're found in Revoked Certificates instead.
/// </summary>
public static class Ccadb
{
    /// <summary>Where CCADB publishes it.</summary>
    public static Uri Address { get; } = new("https://ccadb.my.salesforce-sites.com/mozilla/PublicAllIntermediateCertsWithPEMCSV");

    /// <summary>Why these bytes aren't the list, or null if they are.</summary>
    public static string? WhyNot(byte[] bytes)
    {
        try
        {
            return Parse(bytes).Count == 0 ? "it has no certificates" : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or CryptographicException or FormatException)
        {
            return exception.Message;
        }
    }

    /// <summary>The certificates, in the list's order, as items of the book named, without their places or revocations.</summary>
    public static IReadOnlyList<CaCertificate> Parse(byte[] csv, string book = "CA Certificates")
    {
        var rows = Csv.Read(System.Text.Encoding.UTF8.GetString(csv));
        if (rows.Count == 0)
            throw new InvalidDataException("it's empty");
        var header = rows[0];
        int Column(string name) => header.IndexOf(name) is >= 0 and var i ? i : throw new InvalidDataException($"it has no {name} column");
        int pem = Column("PEM Info"), owner = Column("CA Owner"), parent = Column("Parent Name");
        var items = new List<CaCertificate>();
        foreach (var row in rows.Skip(1))
        {
            if (row.Count <= pem || row[pem].Trim('\'', ' ', '\n', '\r') is not { Length: > 0 } text)
                continue;
            using var certificate = X509Certificate2.CreateFromPem(text);
            items.Add(CaCertificate.Of(certificate, book) with { Owner = row[owner], IssuedBy = row[parent] });
        }
        return items;
    }
}

/// <summary>Reads CSV as RFC 4180 has it: fields in quotes may hold commas, line breaks and doubled quotes.</summary>
internal static class Csv
{
    public static List<List<string>> Read(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                row.Add(field.ToString());
                field.Clear();
                if (row.Count > 1 || row[0].Length > 0)
                    rows.Add(row);
                row = [];
            }
            else
            {
                field.Append(c);
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
