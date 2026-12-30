using System.Net;
using System.Net.Sockets;
using Meep2.SDK.Security;

namespace Meep2.Shared;

/// <summary>
/// Connects only to addresses a <see cref="NetworkReach"/> allows (Q313): for a message that may send to
/// <c>meep.network.send:public</c> or <c>:private</c> addresses but not to the host by name. The name is resolved
/// when connecting, and only addresses of the right kind are tried, so what the check saw is what's connected to.
/// </summary>
public static class Reaching
{
    /// <summary>A socket connected to <paramref name="host"/> at an address <paramref name="reach"/> allows.</summary>
    /// <exception cref="PermissionDeniedException">None of the host's addresses is one it allows.</exception>
    public static async ValueTask<Socket> ConnectAsync(string host, int port, NetworkReach reach, CancellationToken cancellationToken)
    {
        var name = host.Trim('[', ']');
        IPAddress[] addresses = IPAddress.TryParse(name, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(name, cancellationToken).ConfigureAwait(false);
        var allowed = addresses.Where(address => reach.Allows(address)).ToArray();
        if (allowed.Length == 0)
        {
            throw new PermissionDeniedException(new PermissionName(MeepPermissions.NetworkSend),
                $"{name} is at {string.Join(", ", addresses.Select(a => a.ToString()))}, and the message may send only to {reach.Describe()} addresses there (meep.network.send:{reach.Describe()}).");
        }
        return await Racing.ConnectAsync(allowed, port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An HTTP handler for connections limited to <paramref name="reach"/>, or one with no limit for
    /// <see cref="NetworkReach.Any"/>. Each reach has a pool of its own, so a connection made without a limit is never
    /// reused for a request that has one. Either way it races a name's addresses (<see cref="Racing"/>, Q331).
    /// </summary>
    /// <remarks>
    /// <para>
    /// With no limit, it uses the usual proxy for everywhere but this machine (<see cref="ProxyToOthers"/>, Q992). With
    /// one, it uses none (Q994): the address checked as it connects would be the proxy's, and only the proxy would know
    /// where the request went from there.
    /// </para>
    /// <para>
    /// It doesn't follow redirects: where one leads must be checked as the first address was, by what the message holds
    /// and how sensitive it is, which only the caller can do. Fetch, Send and scripts do, and follow them; a WebSocket's
    /// handshake fails (<see cref="WebSocketHandshake"/>, Q996).
    /// </para>
    /// </remarks>
    public static SocketsHttpHandler Handler(NetworkReach reach)
    {
        var handler = new SocketsHttpHandler { Proxy = ProxyToOthers.Usual, UseProxy = reach == NetworkReach.Any };
        handler.ConnectCallback = reach == NetworkReach.Any
            ? async (context, cancellationToken) =>
                new NetworkStream(await Racing.ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false), ownsSocket: true)
            : async (context, cancellationToken) =>
                new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, reach, cancellationToken).ConfigureAwait(false), ownsSocket: true);
        handler.AllowAutoRedirect = false;
        return handler;
    }

    // Invokers for WebSockets limited to one reach, kept for the process, as a WebSocket may use its invoker for as long
    // as it's open.
    private static readonly HttpMessageInvoker s_any = new(Handler(NetworkReach.Any));
    private static readonly HttpMessageInvoker s_public = new(Handler(NetworkReach.Public));
    private static readonly HttpMessageInvoker s_private = new(Handler(NetworkReach.Private));

    /// <summary>The invoker for a WebSocket's handshake limited to <paramref name="reach"/>, or with no limit for <see cref="NetworkReach.Any"/>.</summary>
    public static HttpMessageInvoker Invoker(NetworkReach reach) => reach switch
    {
        NetworkReach.Any => s_any,
        NetworkReach.Public => s_public,
        _ => s_private,
    };

    /// <summary>The refusal inside <paramref name="exception"/>, as HTTP and WebSocket clients wrap what a connection callback throws, or null.</summary>
    public static PermissionDeniedException? Refusal(Exception exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is PermissionDeniedException denied)
                return denied;
        }
        return null;
    }
}
