using System.Net;
using System.Security.Cryptography.X509Certificates;
using Meep2.Runtime;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Meep2.Daemon;

/// <summary>
/// The daemon's API for clients on other machines (Q63's later step): an https:// address from the settings'
/// <c>listen</c>, with the daemon's certificate, and with <c>client-certificate=required</c>, mutual TLS, admitting only
/// clients whose certificate verifies against a root in the trust store, as <c>Verify.Certificate</c> checks one.
/// Every request on it must still present a credential and be signed: TLS keeps it private, and a client certificate
/// keeps strangers from reaching the API at all, but the credential says what the client may do.
/// </summary>
/// <param name="Endpoint">Where to listen.</param>
/// <param name="Https">The TLS settings.</param>
/// <param name="Certificates">What it shows clients: its certificate, then those between it and its root that are in the same file.</param>
internal sealed record RemoteListener(IPEndPoint Endpoint, HttpsConnectionAdapterOptions Https, IReadOnlyList<X509Certificate2> Certificates)
{
    /// <summary>The listener <paramref name="remote"/> describes, checking client certificates at <paramref name="gate"/>.</summary>
    /// <exception cref="DaemonException">The address isn't an https:// address with an IP host, or the certificate can't be loaded.</exception>
    public static RemoteListener Of(RemoteAccess remote, ClientGate gate)
    {
        if (!Uri.TryCreate(remote.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new DaemonException(0, $"The daemon's listen is an https:// address, as in https://0.0.0.0:7380, not {remote.Url}.");
        var host = url.Host.Trim('[', ']');
        IPAddress address;
        if (host == "localhost")
            address = IPAddress.Loopback;
        else if (!IPAddress.TryParse(host, out address!))
            throw new DaemonException(0, $"The daemon's listen needs an address to bind to, such as 0.0.0.0 for every network or 127.0.0.1, not the name {host}. Put names it's known by in meep-names.");
        Meep2.Modules.ServerCertificate server;
        try
        {
            server = Meep2.Modules.ServerCertificates.Load(remote.Certificate, remote.Key);
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or IOException)
        {
            throw new DaemonException(0, $"The daemon's certificate, {remote.Certificate}, couldn't be loaded: {exception.Message}");
        }
        return new RemoteListener(new IPEndPoint(address, url.Port), new HttpsConnectionAdapterOptions
        {
            ServerCertificate = server.Certificate,
            // Those between it and its root go with it, or a client that trusts only the root couldn't reach it.
            ServerCertificateChain = [.. server.Between],
            ClientCertificateMode = remote.ClientCertificate switch
            {
                Meep2.Modules.ClientCertificates.Required => ClientCertificateMode.RequireCertificate,
                Meep2.Modules.ClientCertificates.Optional => ClientCertificateMode.AllowCertificate,
                _ => ClientCertificateMode.NoCertificate,
            },
            // A certificate a client shows must verify against the trust store's roots, whether or not one is required.
            ClientCertificateValidation = (presented, chain, _) =>
                gate.VerifyCertificate(presented, chain is null ? [] : chain.ChainElements.Skip(1).Select(e => e.Certificate)).Success,
        }, [server.Certificate, .. server.Between]);
    }
}
