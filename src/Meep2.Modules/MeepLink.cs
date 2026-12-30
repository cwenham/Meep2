using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using Meep2.Codec;
using Meep2.SDK.Modules;
using Meep2.SDK.Security;
using Meep2.Shared;
using Microsoft.AspNetCore.Http;

namespace Meep2.Modules;

/// <summary>
/// A meep:// connection between two daemons for one of the daemon's own inboxes, such as <c>@raft</c>, rather than a
/// pipeline's: the same handshake a Send and a Listen make, each end proving who it is with its peer identity (Q451),
/// then frames each way until it closes. Raft carries its messages this way (raft.md, "Over meep://").
/// </summary>
public sealed class MeepLink : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly IDisposable? _owned;
    private readonly PeerPacker _packer = new();
    private readonly PeerUnpacker _unpacker;
    private readonly SemaphoreSlim _sending = new(1, 1);

    private MeepLink(WebSocket socket, IDisposable? owned, PeerCheck peer, string? daemon, TimeSpan clockOffset, string remote, int maxBytes)
    {
        _socket = socket;
        _owned = owned;
        Peer = peer;
        Daemon = daemon;
        ClockOffset = clockOffset;
        Remote = remote;
        _unpacker = new PeerUnpacker(maxBytes);
        MaxBytes = maxBytes;
    }

    /// <summary>What the other daemon proved: its credential, checked against this daemon's trust store.</summary>
    public PeerCheck Peer { get; }

    /// <summary>The fingerprint of the key the other daemon proved itself with, as in SHA256:….</summary>
    public string PeerKey => Peer.Verified?.Subject is Credential credential ? credential.KeyFingerprint : Peer.Who;

    /// <summary>The ID the other daemon gave for itself, which its credential vouches for only as part of a membership that names both.</summary>
    public string? Daemon { get; }

    /// <summary>How far the other daemon's clock was ahead of this one's as the link opened, round trip included.</summary>
    public TimeSpan ClockOffset { get; }

    /// <summary>Where the other end is, for messages.</summary>
    public string Remote { get; }

    /// <summary>The longest message either way, in bytes.</summary>
    public int MaxBytes { get; }

    /// <summary>Whether it's still open.</summary>
    public bool IsOpen => _socket.State == WebSocketState.Open;

    /// <summary>
    /// Connects to another daemon's inbox, proves who this daemon is with its peer identity, and checks that the other
    /// daemon may receive (<c>meep.peer.receive</c>).
    /// </summary>
    /// <param name="address">The other daemon's inbox, as in <c>meep://strawberry.local/@raft</c>.</param>
    /// <param name="trust">This daemon's trust: it proves who this daemon is and checks the other.</param>
    /// <param name="daemonId">This daemon's ID, said in its hello.</param>
    /// <param name="clock">The clock the handshake's stamps are read on.</param>
    /// <param name="maxBytes">The longest message to take.</param>
    /// <param name="cancellationToken">Gives up.</param>
    /// <exception cref="IOException">It couldn't connect, or was redirected, or the other end hung up.</exception>
    /// <exception cref="WebSocketException">It couldn't connect.</exception>
    /// <exception cref="InvalidOperationException">The other daemon isn't trusted, or this one can't prove who it is.</exception>
    public static async Task<MeepLink> ConnectAsync(MeepAddress address, PeerTrust trust, string? daemonId, TimeProvider clock, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(clock);
        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(MeepWire.Subprotocol);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        // Any certificate will do: both daemons sign its hash, so one shown by a machine in the middle fails (Q451).
        X509Certificate2? server = null;
        var handler = Reaching.Handler(NetworkReach.Any);
        handler.UseProxy = false;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            server = certificate is null ? null : new X509Certificate2(certificate);
            return certificate is not null;
        };
        var invoker = new HttpMessageInvoker(handler);
        try
        {
            using (var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                opening.CancelAfter(MeepWire.HandshakeWithin);
                await WebSocketHandshake.ConnectAsync(socket, address.WebSocket, invoker, opening.Token).ConfigureAwait(false);
            }
            using (server)
            {
                var binding = ConnectionChallenge.BindingOf(server);
                var challenge = await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false)
                    ?? throw new IOException(Closed(socket, "before its challenge"));
                if (!ConnectionChallenge.TryReadChallenge(challenge, out var theirs))
                    throw new IOException("Its first message wasn't a challenge: it may not be a meep:// inbox.");
                await MeepWire.SendLineAsync(socket, await trust.AnswerAsync(theirs, address.Signed, binding, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                var ours = trust.Challenge();
                await MeepWire.SendLineAsync(socket, new MeepHello(Guid.NewGuid(), ours, MeepWire.Now(clock), daemonId).ToLine(), cancellationToken).ConfigureAwait(false);
                var answer = await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false);
                if (answer is null)
                {
                    trust.ForgetChallenge(ours);
                    throw new IOException(Closed(socket, "instead of answering this daemon's credential"));
                }
                if (!ConnectionChallenge.TryReadAnswer(answer, out var signedFor, out _, out _) || signedFor != address.Signed)
                    throw new InvalidOperationException($"It answered this daemon's challenge for {signedFor}, not {address.Signed}.");
                var receiver = trust.CheckAnswer(ours, answer, binding, PeerEnd.Receiver, address.Host!);
                if (receiver.Refusal is { } refusal)
                {
                    await MeepWire.CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Not trusted here.").ConfigureAwait(false);
                    throw new InvalidOperationException($"It isn't trusted to receive: {refusal}");
                }
                if (await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false) is not { } welcomeLine || MeepWelcome.Read(welcomeLine) is not { } welcome)
                    throw new IOException(Closed(socket, "instead of welcoming this daemon"));
                var offset = TimeSpan.FromMilliseconds(welcome.Clock - MeepWire.Now(clock));
                return new MeepLink(socket, new Owned(invoker), receiver, welcome.Daemon, offset, address.Signed, maxBytes);
            }
        }
        catch
        {
            socket.Dispose();
            invoker.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Takes a connection to one of the daemon's own inboxes: challenges the other daemon, checks that it may send to
    /// <paramref name="inbox"/> (<c>meep.peer.send</c>), and answers its challenge. Null if the handshake failed, which
    /// <paramref name="notice"/> is told of; the connection is closed then.
    /// </summary>
    public static async Task<MeepLink?> AcceptAsync(HttpContext http, string? binding, string inbox, PeerTrust trust, string? daemonId, TimeProvider clock, int maxBytes, Action<string> notice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(notice);
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = 400;
            return null;
        }
        WebSocket socket;
        try
        {
            socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = http.WebSockets.WebSocketRequestedProtocols.Contains(MeepWire.Subprotocol) ? MeepWire.Subprotocol : null,
                KeepAliveInterval = TimeSpan.FromSeconds(30),
                KeepAliveTimeout = TimeSpan.FromSeconds(30),
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or InvalidOperationException)
        {
            return null;
        }
        var remote = http.Connection.RemoteIpAddress is { } ip ? new IPEndPoint(ip, http.Connection.RemotePort).ToString() : "another daemon";
        try
        {
            var nonce = trust.Challenge();
            await MeepWire.SendLineAsync(socket, ConnectionChallenge.ChallengeLine(nonce), cancellationToken).ConfigureAwait(false);
            var answer = await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false);
            var answeredAt = MeepWire.Now(clock);
            if (answer is null)
            {
                trust.ForgetChallenge(nonce);
                socket.Dispose();
                return null;
            }
            var sender = trust.CheckAnswer(nonce, answer, binding, PeerEnd.Sender, inbox);
            if (sender.Refusal is { } refusal)
                return await RefuseAsync(socket, $"refused a connection from {remote} to {inbox}: {refusal}", refusal, notice).ConfigureAwait(false);
            if (!ConnectionChallenge.TryReadAnswer(answer, out var address, out _, out _))
                return await RefuseAsync(socket, $"refused a connection from {remote} to {inbox}: its answer can't be read", "Its answer can't be read.", notice).ConfigureAwait(false);
            if (await MeepWire.ReceiveLineAsync(socket, cancellationToken).ConfigureAwait(false) is not { } helloLine || MeepHello.Read(helloLine) is not { } hello)
                return await RefuseAsync(socket, $"refused a connection from {remote} to {inbox}: no MEEP-HELLO", "Its second line wasn't a MEEP-HELLO.", notice).ConfigureAwait(false);
            string ours;
            try
            {
                ours = await trust.AnswerAsync(hello.Nonce, address, binding, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                return await RefuseAsync(socket, $"couldn't prove who this daemon is to {sender.Who}: {exception.Message}", $"This daemon can't prove who it is: {exception.Message}", notice).ConfigureAwait(false);
            }
            await MeepWire.SendLineAsync(socket, ours, cancellationToken).ConfigureAwait(false);
            await MeepWire.SendLineAsync(socket, new MeepWelcome(0, 1, [], MeepWire.Now(clock), daemonId, 0).ToLine(), cancellationToken).ConfigureAwait(false);
            var offset = hello.Clock == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(hello.Clock - answeredAt);
            return new MeepLink(socket, owned: null, sender, hello.Daemon, offset, remote, maxBytes);
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            socket.Dispose();
            return null;
        }
    }

    /// <summary>Sends frames as one message. Safe to call from more than one thread.</summary>
    /// <exception cref="WebSocketException">The connection has gone.</exception>
    public async Task SendAsync(IEnumerable<PeerFrame> frames, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await MeepWire.SendFramesAsync(_socket, _packer, frames, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>The frames that come, until the connection closes.</summary>
    /// <exception cref="RecordingFormatException">The other end sent something that isn't frames, or too much at once.</exception>
    public IAsyncEnumerable<PeerFrame> ReceiveAsync(CancellationToken cancellationToken) =>
        MeepWire.ReceiveFramesAsync(_socket, _unpacker, MaxBytes, cancellationToken);

    /// <summary>Closes the connection, saying why.</summary>
    public Task CloseAsync(string why) => MeepWire.CloseAsync(_socket, WebSocketCloseStatus.NormalClosure, why);

    /// <summary>Closes the connection because the other end did something wrong.</summary>
    public Task RefuseAsync(string why) => MeepWire.CloseAsync(_socket, WebSocketCloseStatus.PolicyViolation, why);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await MeepWire.CloseAsync(_socket, WebSocketCloseStatus.NormalClosure, "Goodbye.").ConfigureAwait(false);
        _socket.Dispose();
        _owned?.Dispose();
        _packer.Dispose();
        _unpacker.Dispose();
        _sending.Dispose();
    }

    private static async Task<MeepLink?> RefuseAsync(WebSocket socket, string notice, string why, Action<string> tell)
    {
        tell(notice);
        await MeepWire.CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, why).ConfigureAwait(false);
        socket.Dispose();
        return null;
    }

    private static string Closed(WebSocket socket, string when) =>
        socket.CloseStatusDescription is { Length: > 0 } why ? $"It closed the connection {when}: {why}" : $"It closed the connection {when}.";

    private sealed class Owned(HttpMessageInvoker invoker) : IDisposable
    {
        public void Dispose() => invoker.Dispose();
    }
}
