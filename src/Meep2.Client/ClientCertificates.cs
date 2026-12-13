using System.Security.Cryptography.X509Certificates;

namespace Meep2.Client;

/// <summary>Loads a client's TLS certificate for mutual TLS, as the daemon's client needs.</summary>
internal static class TlsClientCertificates
{
    /// <summary>
    /// Loads a certificate and its key: a PKCS#12 file (.pfx or .p12) without a password, or a PEM file, with its key in
    /// it or in <paramref name="key"/>.
    /// </summary>
    public static X509Certificate2 Load(string certificate, string? key)
    {
        var path = Meep2.Shared.HomeFolder.Expand(certificate);
        if (path.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
            return X509CertificateLoader.LoadPkcs12FromFile(path, password: null);
        var loaded = key is null
            ? X509Certificate2.CreateFromPemFile(path)
            : X509Certificate2.CreateFromPemFile(path, Meep2.Shared.HomeFolder.Expand(key));
        // A key .NET read from a PEM file can be backed by a temporary file. Copying it into memory lets the file go.
        return X509CertificateLoader.LoadPkcs12(loaded.Export(X509ContentType.Pkcs12), password: null);
    }
}
