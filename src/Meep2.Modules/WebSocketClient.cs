using Meep2.Shared;
using System.Net.WebSockets;
using Meep2.SDK.Security;
using Meep2.SDK.Messages;
using Meep2.SDK.Modules;

namespace Meep2.Modules;

/// <summary>A WebSocket Send opened to a server.</summary>
/// <remarks>
/// To a host known to be Meep, each Send module has a connection of its own, which gives its origin in the handshake
/// as <c>baggage</c> (Q216). Elsewhere a connection is shared by every Send using its address (Q156), and its
/// handshake asks whether the other end is Meep; if the answer says so, each Send moves to a connection of its own
/// with its next message.
/// </remarks>
/// <param name="uri">Where it connects.</param>
/// <param name="parameters">The parameters of the Send that opened it.</param>
/// <param name="hostId">The host ID of the Send that opened it, or null for none, which asks nothing.</param>
/// <param name="origin">For a Send's own connection to a Meep host, its origin; null for a shared connection.</param>
/// <param name="reach">The addresses it may connect to (Q313); a connection limited to some isn't shared with others.</param>
internal sealed class WebSocketClient(Uri uri, SendWebSocketParameters parameters, string? hostId = null, string? origin = null, NetworkReach reach = NetworkReach.Any)
    : SharedClient(Key(uri, origin, reach), uri.OriginalString, parameters.Tries, parameters.RetryDelay)
{
    private volatile WebSocketLink? _link;
    private HttpMessageInvoker? _invoker;

    /// <summary>The key of the connection to an address: shared, or for one Send's origin alone.</summary>
    public static string Key(Uri uri, string? origin = null, NetworkReach reach = NetworkReach.Any) =>
        (origin is null ? $"WebSocket {uri.AbsoluteUri}" : $"WebSocket {uri.AbsoluteUri} from {origin}")
        + (reach == NetworkReach.Any ? "" : $" ({reach.Describe()} addresses only)");

    public override string Endpoint { get; } = Peers.EndpointOf(uri) ?? uri.Authority;

    public override Exit Exit { get; } = Exit.To(uri);

    protected override async Task OpenAsync(CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = parameters.Ping;
        if (parameters.Ping > TimeSpan.Zero)
            socket.Options.KeepAliveTimeout = parameters.Ping;
        var marked = MeepHosts.Marked.Nothing;
        if (hostId is not null)
        {
            socket.Options.CollectHttpResponseDetails = true;
            if (origin is not null)
            {
                socket.Options.SetRequestHeader("baggage", MeepHosts.BaggageOf(origin));
                marked = MeepHosts.Marked.Origin;
            }
            else
            {
                socket.Options.SetRequestHeader(Peers.HostHeader, Peers.Ask);
                marked = MeepHosts.Marked.Asked;
            }
        }
        // A Send that answers challenges notes the server's certificate, which its answer covers under TLS.
        var proving = parameters.Credential is not null && parameters.Identity is not null;
        System.Security.Cryptography.X509Certificates.X509Certificate? server = null;
        bool Seen(object sender, System.Security.Cryptography.X509Certificates.X509Certificate? certificate, System.Security.Cryptography.X509Certificates.X509Chain? chain, System.Net.Security.SslPolicyErrors errors)
        {
            server = certificate is null ? null : new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate);
            return errors == System.Net.Security.SslPolicyErrors.None;
        }
        try
        {
            if (!proving)
            {
                await socket.ConnectAsync(uri, Reaching.Invoker(reach), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var handler = Reaching.Handler(reach);
                handler.SslOptions.RemoteCertificateValidationCallback = Seen;
                _invoker = new HttpMessageInvoker(handler);
                await socket.ConnectAsync(uri, _invoker, cancellationToken).ConfigureAwait(false);
            }
            if (proving)
                await AnswerAsync(socket, server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (Reaching.Refusal(exception) is { } denied)
        {
            socket.Dispose();
            throw denied;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        if (marked != MeepHosts.Marked.Nothing)
        {
            var answer = socket.HttpResponseHeaders is { } headers
                && headers.FirstOrDefault(h => h.Key.Equals(Peers.HostHeader, StringComparison.OrdinalIgnoreCase)).Value is { } values
                ? values.FirstOrDefault()
                : null;
            MeepId = MeepHosts.Answered(Endpoint, answer, marked);
            socket.HttpResponseHeaders = null;
        }
        _link = new WebSocketLink(socket, parameters.MaxQueued);
    }

    // Answers the server's challenge, its first message, with the credential (Q253).
    private async Task AnswerAsync(ClientWebSocket socket, System.Security.Cryptography.X509Certificates.X509Certificate? server, CancellationToken cancellationToken)
    {
        using var within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        within.CancelAfter(Proving.AnswerWithin);
        var buffer = new byte[Proving.MaxAnswer];
        var count = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            if (count == buffer.Length)
                throw new IOException("the server's first message was too long to be a challenge to answer with the credential");
            result = await socket.ReceiveAsync(buffer.AsMemory(count), within.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new IOException("the server closed the connection before a challenge to answer with the credential");
            count += result.Count;
        }
        while (!result.EndOfMessage);
        using var prover = ConnectionProver.Load(parameters.Credential!, parameters.Identity!);
        var answer = await prover.AnswerAsync(System.Text.Encoding.UTF8.GetString(buffer, 0, count), uri.OriginalString, server, cancellationToken).ConfigureAwait(false);
        await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(answer), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
    }

    protected override async IAsyncEnumerable<object> ReadAsync()
    {
        var link = _link ?? throw new IOException("not connected");
        await foreach (var frame in link.ReceiveAsync(parameters.MaxSize, CancellationToken.None).ConfigureAwait(false))
            yield return frame;
    }

    protected override async Task<long> WriteAsync(Message message, string? text, string? end, CancellationToken cancellationToken)
    {
        var link = _link ?? throw new IOException("not connected");
        var frame = await Frames.ForAsync(message, text, cancellationToken).ConfigureAwait(false);
        await link.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        return frame.Bytes.Length;
    }

    protected override long SizeOf(object payload) => ((Frame)payload).Bytes.Length;

    protected override async Task CloseConnectionAsync()
    {
        if (_link is { } link)
            await link.CloseAsync(WebSocketCloseStatus.NormalClosure, "Goodbye.").ConfigureAwait(false);
        _invoker?.Dispose();
    }

    protected override int? CloseStatus => _link?.CloseStatus;

    protected override Message Incoming(object payload, long connection) =>
        WebSocketListen.Received((Frame)payload, Address, null, connection);

    protected override Message Connected(long connection) => new WebSocketConnected { Url = Address, Connection = connection };

    protected override Message Disconnected(long connection, string reason, int? status) =>
        new WebSocketDisconnected { Url = Address, Connection = connection, Reason = reason, CloseStatus = status };
}
