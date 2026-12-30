using System.Net.WebSockets;

namespace Meep2.Shared;

/// <summary>
/// Opens a WebSocket to the address asked for and nowhere else. A redirect fails it with a
/// <see cref="RedirectedException"/>, as in a browser: whether a message may go somewhere, by its permissions and by how
/// sensitive it is, was decided for the address asked for, as was any proof of who is asking (flows.md, Q996).
/// </summary>
public static class WebSocketHandshake
{
    /// <summary>Connects <paramref name="socket"/>, and returns the headers of the server's answer, which the socket doesn't keep.</summary>
    /// <param name="socket">The socket, with its options set.</param>
    /// <param name="address">A ws:// or wss:// address.</param>
    /// <param name="invoker">What makes the connection: one whose handler doesn't follow redirects itself, as <see cref="Reaching.Handler"/>'s doesn't.</param>
    /// <param name="cancellationToken">Gives up.</param>
    /// <exception cref="RedirectedException">The server answered with a redirect.</exception>
    /// <exception cref="WebSocketException">It couldn't connect.</exception>
    public static async Task<IReadOnlyDictionary<string, IEnumerable<string>>> ConnectAsync(ClientWebSocket socket, Uri address, HttpMessageInvoker invoker, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(address);
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await socket.ConnectAsync(address, invoker, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException exception) when (Redirects.WhereTo(socket.HttpStatusCode, address, Location(socket)) is { } to)
        {
            throw new RedirectedException((int)socket.HttpStatusCode, to, exception);
        }
        var headers = socket.HttpResponseHeaders;
        socket.HttpResponseHeaders = null;
        return headers ?? new Dictionary<string, IEnumerable<string>>();
    }

    private static string? Location(ClientWebSocket socket) =>
        socket.HttpResponseHeaders?.FirstOrDefault(header => header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
}

/// <summary>A server answered a WebSocket's handshake with a redirect, which isn't followed.</summary>
/// <param name="status">The status it answered with.</param>
/// <param name="to">Where to, as <see cref="Redirects.WhereTo"/> says it.</param>
/// <param name="cause">What the handshake failed with.</param>
public sealed class RedirectedException(int status, string to, Exception? cause = null)
    : IOException($"The server redirected the connection to {to}, and a WebSocket doesn't follow a redirect.", cause)
{
    /// <summary>What can be said of it without where it leads.</summary>
    public const string SafeReason = "The server redirected the connection, and a WebSocket doesn't follow a redirect.";

    /// <summary>The status the server answered with.</summary>
    public int Status { get; } = status;

    /// <summary>Where it leads: a scheme, host and port, or <c>another path there</c>.</summary>
    public string To { get; } = to;
}
