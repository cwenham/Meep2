using System.Net;
using Meep2.SDK.Security;

namespace Meep2.Shared;

/// <summary>
/// The proxy that requests go through, such as the one <c>http_proxy</c> or the system's settings name, for every address
/// but this machine's own, which are always connected to directly (sensitivity.md, Q992).
/// </summary>
/// <remarks>
/// <para>
/// .NET asks a proxy for <c>localhost</c> as it does for anywhere else, and the proxy may be on another machine. What
/// may only go to a program on this one would leave it on the way, unencrypted if the address is <c>http://</c>. So every
/// HTTP handler Meep makes has this as its proxy, or none.
/// </para>
/// <para>
/// Which addresses are this machine's is <see cref="Exit.To(Uri, bool)"/>'s to say, so what's cleared to go to this
/// machine and what's kept from the proxy can't differ. A handler asks for each request and each redirect it follows.
/// </para>
/// <para>
/// Where the system lists several proxies for an address, as Windows can, only the first is tried: .NET goes on to the
/// next only for a proxy of its own.
/// </para>
/// </remarks>
public sealed class ProxyToOthers : IWebProxy
{
    private readonly IWebProxy? _proxy;

    private ProxyToOthers()
    {
    }

    /// <summary>A proxy for everywhere but this machine.</summary>
    /// <param name="proxy">The proxy, which may have addresses of its own that it's not for.</param>
    public ProxyToOthers(IWebProxy proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        _proxy = proxy;
    }

    /// <summary>The process's usual proxy (<see cref="HttpClient.DefaultProxy"/>), looked up for each request, for everywhere but this machine.</summary>
    public static ProxyToOthers Usual { get; } = new();

    /// <summary>
    /// Makes this process's usual proxy one for everywhere but this machine, for the HTTP clients Meep doesn't make
    /// itself, such as a plugin's or the telemetry exporter's. It's for a program to call as it starts, before anything
    /// uses the network: a library has no business changing it.
    /// </summary>
    public static void MakeUsual()
    {
        if (HttpClient.DefaultProxy is not ProxyToOthers)
            HttpClient.DefaultProxy = new ProxyToOthers(HttpClient.DefaultProxy);
    }

    /// <inheritdoc/>
    public ICredentials? Credentials
    {
        get => Proxy.Credentials;
        set => Proxy.Credentials = value;
    }

    private IWebProxy Proxy => _proxy ?? HttpClient.DefaultProxy;

    /// <inheritdoc/>
    public Uri? GetProxy(Uri destination) => IsThisMachine(destination) ? null : Proxy.GetProxy(destination);

    /// <inheritdoc/>
    public bool IsBypassed(Uri host) => IsThisMachine(host) || Proxy.IsBypassed(host);

    private static bool IsThisMachine(Uri address) => Exit.To(address).Kind == ExitKind.ThisMachine;
}
