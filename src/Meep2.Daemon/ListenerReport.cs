using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meep2.Daemon.Subscriptions;
using Meep2.Modules;

namespace Meep2.Daemon;

/// <summary>
/// Says where a daemon takes clients from other machines, and the certificate it shows them, for <c>GET /listener</c>
/// and <c>meep daemon listener</c>: the running daemon's, or what its settings say it will be.
/// </summary>
internal static class ListenerReport
{
    /// <summary>A running daemon's, with the certificate it loaded as it started.</summary>
    public static ListenerInfo Of(DaemonOptions options, RemoteListener? listener, HostInfo host) =>
        options.Remote is { } remote && listener is not null
            ? Describe(new ListenerInfo(host.Id, "daemon"), remote, options.MeepNames, listener.Certificates, host)
            : new ListenerInfo(host.Id, "daemon");

    /// <summary>What a daemon with these settings would have if it started now, from the certificate file as it is.</summary>
    /// <exception cref="CryptographicException">The certificate file can't be read as one.</exception>
    public static async Task<ListenerInfo> OfAsync(DaemonConfig settings, string home, CancellationToken cancellationToken)
    {
        var info = new ListenerInfo(HostIdentity.IdOf(home), "settings");
        if (settings.Remote is not { } remote)
            return info;
        var host = new HostInfo(info.Id, await MachineAddresses.NamesAsync(cancellationToken).ConfigureAwait(false), MachineAddresses.Addresses(), MeepDaemon.Build, 0);
        return Describe(info, remote, settings.MeepNames, ServerCertificates.Chain(remote.Certificate), host);
    }

    private static ListenerInfo Describe(ListenerInfo info, RemoteAccess remote, IReadOnlyList<string> names, IReadOnlyList<X509Certificate2> certificates, HostInfo host) =>
        info with
        {
            Listen = remote.Url,
            Addresses = [.. names.Concat(Bound(new Uri(remote.Url), host)).Select(name => Address(name, new Uri(remote.Url).Port)).Distinct(StringComparer.OrdinalIgnoreCase)],
            Names = names,
            ClientCertificate = remote.ClientCertificate.ToString().ToLowerInvariant(),
            Certificate = certificates[0].ExportCertificatePem(),
            Chain = [.. certificates.Skip(1).Select(c => c.ExportCertificatePem())],
            Fingerprint = certificates[0].GetCertHashString(HashAlgorithmName.SHA256),
            Expires = certificates[0].NotAfter.ToUniversalTime(),
        };

    // The hosts a listen address can be reached by: its own, or for every network, the machine's names and addresses.
    private static IEnumerable<string> Bound(Uri listen, HostInfo host)
    {
        var bound = listen.Host.Trim('[', ']');
        if (!IPAddress.TryParse(bound, out var address))
            return [bound];
        return address.Equals(IPAddress.IPv6Any) ? host.Names.Concat(host.Addresses)
            : address.Equals(IPAddress.Any) ? host.Names.Concat(host.Addresses.Where(a => !a.Contains(':', StringComparison.Ordinal)))
            : [bound];
    }

    // A host, or a host and port as meep-names may have it, as an https:// address.
    private static string Address(string name, int port)
    {
        if (IPAddress.TryParse(name, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            name = $"[{name.Trim('[', ']')}]";
        var hasPort = name.LastIndexOf(':') > name.LastIndexOf(']');
        return hasPort ? $"https://{name}" : $"https://{name}:{port}";
    }
}
