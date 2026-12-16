using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Meep2.Modules;

/// <summary>A certificate and key as read from their files, before they're loaded, and what they're known by.</summary>
internal sealed class CertificateFiles
{
    private CertificateFiles(byte[] certificate, byte[]? key, bool pkcs12)
    {
        Certificate = certificate;
        Key = key;
        Pkcs12 = pkcs12;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData([pkcs12 ? (byte)1 : (byte)0]);
        hash.AppendData(BitConverter.GetBytes(certificate.Length));
        hash.AppendData(certificate);
        hash.AppendData(key ?? []);
        Id = Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>The certificate file's contents.</summary>
    public byte[] Certificate { get; }

    /// <summary>The key file's contents, when the key is apart.</summary>
    public byte[]? Key { get; }

    /// <summary>Whether the certificate is a PKCS#12 file (.pfx or .p12), rather than PEM.</summary>
    public bool Pkcs12 { get; }

    /// <summary>A hash of the contents, the same for the same files wherever they're kept.</summary>
    public string Id { get; }

    /// <summary>Reads a PKCS#12 file without a password, or a PEM file with its key in it or in <paramref name="key"/>.</summary>
    public static CertificateFiles Read(string certificate, string? key)
    {
        var path = Path.GetFullPath(certificate);
        var pkcs12 = Path.GetExtension(path).ToLowerInvariant() is ".pfx" or ".p12";
        return new CertificateFiles(File.ReadAllBytes(path), key is null ? null : File.ReadAllBytes(Path.GetFullPath(key)), pkcs12);
    }

    /// <summary>Loads the certificate and key, ready for TLS. Each call loads them afresh.</summary>
    public X509Certificate2 Load()
    {
        if (Pkcs12)
            return X509CertificateLoader.LoadPkcs12(Certificate, password: null);
        var text = Encoding.UTF8.GetString(Certificate);
        return ForTls(X509Certificate2.CreateFromPem(text, Key is null ? text : Encoding.UTF8.GetString(Key)));
    }

    /// <summary>
    /// A certificate whose key was made or read in memory, made fit for a TLS server (Q682). On Windows, SChannel can't
    /// use a key kept only in memory, so it goes through PKCS#12 into the key store. macOS has already put it in a
    /// temporary keychain, and OpenSSL on Linux uses it as it is, so elsewhere it's returned unchanged: each trip
    /// through PKCS#12 costs two more keychain operations on macOS. Takes charge of <paramref name="certificate"/>.
    /// </summary>
    public static X509Certificate2 ForTls(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows())
            return certificate;
        using (certificate)
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null);
    }
}

/// <summary>Loads a server's TLS certificate, as Listens do, for hosts such as the daemon's API.</summary>
public static class ServerCertificates
{
    /// <summary>
    /// Loads a certificate and its key: a PKCS#12 file (.pfx or .p12) without a password, or a PEM file, with its key in
    /// it or in <paramref name="key"/>. The certificate is the caller's own, not shared with any Listen.
    /// </summary>
    public static X509Certificate2 Load(string certificate, string? key) => CertificateFiles.Read(certificate, key).Load();
}
