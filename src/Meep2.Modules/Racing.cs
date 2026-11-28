using System.Net;
using System.Net.Sockets;

namespace Meep2.Modules;

/// <summary>
/// Connects to a host by trying each of its addresses, starting the next a quarter of a second after the last, IPv4
/// first, and keeping the first that connects (as Happy Eyeballs, RFC 8305, does), within ten seconds. Trying one after
/// another instead, an address that doesn't answer, as an IPv6 link-local one a <c>.local</c> name often has first,
/// holds a connection up for a minute or more (Q331).
/// </summary>
public static class Racing
{
    private static readonly TimeSpan s_stagger = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_within = TimeSpan.FromSeconds(10);

    /// <summary>A socket connected to one of <paramref name="host"/>'s addresses, resolving it now.</summary>
    /// <exception cref="SocketException">None connected, saying why the last didn't.</exception>
    public static async ValueTask<Socket> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        var name = host.Trim('[', ']');
        IPAddress[] addresses = IPAddress.TryParse(name, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(name, cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(addresses, port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A socket connected to one of <paramref name="addresses"/>.</summary>
    /// <exception cref="SocketException">None connected, saying why the last didn't.</exception>
    public static async ValueTask<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        if (addresses.Count == 0)
            throw new SocketException((int)SocketError.HostNotFound);
        IPAddress[] ordered = [.. addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetworkV6 ? 1 : 0)];
        using var racing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        racing.CancelAfter(s_within);
        var attempts = new List<Task<Socket>>();
        Exception? last = null;
        var next = 0;
        while (next < ordered.Length || attempts.Count > 0)
        {
            if (next < ordered.Length && !racing.IsCancellationRequested)
                attempts.Add(AttemptAsync(new IPEndPoint(ordered[next++], port), racing.Token));
            else if (next < ordered.Length)
                next = ordered.Length;
            if (attempts.Count == 0)
                break;
            var waiting = next < ordered.Length ? Task.Delay(s_stagger, racing.Token) : null;
            var done = await Task.WhenAny(waiting is null ? attempts : [.. attempts, waiting]).ConfigureAwait(false);
            if (done == waiting)
                continue;
            var attempt = (Task<Socket>)done;
            attempts.Remove(attempt);
            if (attempt.IsCompletedSuccessfully)
            {
                await racing.CancelAsync().ConfigureAwait(false);
                foreach (var other in attempts)
                    _ = other.ContinueWith(t => t.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                return attempt.Result;
            }
            last = attempt.Exception?.InnerException ?? last;
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw last as SocketException ?? new SocketException((int)SocketError.TimedOut);
    }

    private static async Task<Socket> AttemptAsync(IPEndPoint address, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
