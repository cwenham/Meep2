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

    /// <summary>
    /// Loads the certificate and key, ready for TLS, with the certificates between it and its root that are in the same
    /// file. Each call loads them afresh.
    /// </summary>
    /// <exception cref="CryptographicException">There's no certificate in the file, or its key isn't there.</exception>
    public ServerCertificate Load()
    {
        var all = LoadAll();
        if (Pkcs12)
            return new ServerCertificate(all[0], [.. all.Skip(1)]);
        all[0].Dispose();
        var text = Encoding.UTF8.GetString(Certificate);
        return new ServerCertificate(ForTls(X509Certificate2.CreateFromPem(text, Key is null ? text : Encoding.UTF8.GetString(Key))), [.. all.Skip(1)]);
    }

    /// <summary>
    /// Loads every certificate in the certificate file, the server's own first. Those from a PKCS#12 file have the keys
    /// that are in it; those from a PEM file have none.
    /// </summary>
    /// <exception cref="CryptographicException">There's no certificate in the file.</exception>
    public IReadOnlyList<X509Certificate2> LoadAll()
    {
        var all = new X509Certificate2Collection();
        if (Pkcs12)
            all = X509CertificateLoader.LoadPkcs12Collection(Certificate, password: null);
        else
            all.ImportFromPem(Encoding.UTF8.GetString(Certificate));
        if (all.Count == 0)
            throw new CryptographicException("There's no certificate in it.");
        // A PEM file has the server's own first; a PKCS#12 file has it with its key, in any place.
        return [.. all.OrderByDescending(c => c.HasPrivateKey)];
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

/// <summary>
/// A server's TLS certificate with its key, and the certificates between it and its root, which go with it so that a
/// client trusting only the root can reach the server (Q861). Disposing it disposes them all.
/// </summary>
/// <param name="certificate">The server's own certificate, with its key.</param>
/// <param name="between">Those that lead from it to its root, if its file has them.</param>
public sealed class ServerCertificate(X509Certificate2 certificate, IReadOnlyList<X509Certificate2> between) : IDisposable
{
    /// <summary>The server's own certificate, with its key.</summary>
    public X509Certificate2 Certificate => certificate;

    /// <summary>The certificates that lead from it to its root. Empty when its file has only its own.</summary>
    public IReadOnlyList<X509Certificate2> Between => between;

    /// <inheritdoc/>
    public void Dispose()
    {
        certificate.Dispose();
        foreach (var other in between)
            other.Dispose();
    }
}

/// <summary>Loads a server's TLS certificate, as Listens do, for hosts such as the daemon's API.</summary>
public static class ServerCertificates
{
    /// <summary>
    /// Loads a certificate and its key: a PKCS#12 file (.pfx or .p12) without a password, or a PEM file, with its key in
    /// it or in <paramref name="key"/>. The certificate is the caller's own, not shared with any Listen.
    /// </summary>
    /// <exception cref="CryptographicException">There's no certificate in the file, or its key isn't there.</exception>
    public static ServerCertificate Load(string certificate, string? key) => CertificateFiles.Read(certificate, key).Load();

    /// <summary>
    /// The certificates in a certificate file, without their keys: the server's own first, then those that lead from it
    /// to its root, if the file has them.
    /// </summary>
    /// <exception cref="CryptographicException">There's no certificate in it.</exception>
    public static IReadOnlyList<X509Certificate2> Chain(string certificate) =>
        [.. CertificateFiles.Read(certificate, null).LoadAll().Select(WithoutKey)];

    private static X509Certificate2 WithoutKey(X509Certificate2 certificate)
    {
        if (!certificate.HasPrivateKey)
            return certificate;
        using (certificate)
            return X509CertificateLoader.LoadCertificate(certificate.RawData);
    }
}
